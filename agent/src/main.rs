mod adapters;
mod detector;
mod discovery;
mod icon;
mod theme_icon;
use discovery::{discover, instance_key, Instance};
use futures_util::StreamExt;
use zbus::{Connection, MatchRule, MessageStream};

use adapters::{App, AvailableApp};
use anyhow::{bail, Context, Result};
use serde::{Deserialize, Serialize};
use std::{
    collections::HashMap,
    hash::{Hash, Hasher},
    time::{Duration, Instant, SystemTime, UNIX_EPOCH},
};
use tokio::{
    io::AsyncWriteExt,
    time::{interval, timeout},
};

#[derive(Clone, Deserialize)]
#[serde(deny_unknown_fields)]
struct Config {
    apps: Vec<App>,
    #[serde(default)]
    sample_intervals: HashMap<String, u64>,
}

struct Tracked {
    app: App,
    detector: detector::Detector,
    icon: detector::IconChanges,
    sample: tokio::sync::mpsc::Sender<()>,
    interval: Duration,
    flashing: bool,
    features: icon::Features,
    last_observation: Option<Instant>,
    observed_flashing: bool,
    observed_attention: Option<bool>,
    next_sample: Instant,
    worker: AbortOnDrop,
}

impl Tracked {
    fn active(&self) -> bool {
        self.flashing || self.observed_attention == Some(true)
    }
    fn request_sample(&mut self, now: Instant) {
        if now >= self.next_sample && self.sample.try_send(()).is_ok() {
            self.next_sample += self.interval;
            if self.next_sample <= now {
                self.next_sample = now + self.interval;
            }
        }
    }
}

struct AbortOnDrop(tokio::task::JoinHandle<()>);
impl Drop for AbortOnDrop {
    fn drop(&mut self) {
        self.0.abort();
    }
}

struct IconSample {
    worker: tokio::task::Id,
    key: String,
    fingerprint: Option<u64>,
    status: Option<bool>,
    at: Instant,
    features: icon::Features,
}

fn track(
    bus: Connection,
    milliseconds: u64,
    instance: Instance,
    key: String,
    results: tokio::sync::mpsc::Sender<IconSample>,
) -> Tracked {
    let (sample, mut requests) = tokio::sync::mpsc::channel(1);
    let _ = sample.try_send(());
    let app = instance.app.clone();
    let worker = tokio::spawn(async move {
        let mut theme_cache = theme_icon::Cache::default();
        let mut theme_path = None;
        let mut previous = (None, None, icon::Features::default());
        while requests.recv().await.is_some() {
            let (pixels, name, status) = tokio::join!(
                async {
                    if instance.pixels {
                        discovery::pixmaps(&bus, &instance.owner, &instance.path)
                            .await
                            .ok()
                    } else {
                        None
                    }
                },
                instance.read(&bus, instance.icon_name, "IconName"),
                instance.read(&bus, instance.status, "Status")
            );
            let name = name.filter(|n| !n.is_empty());
            if previous.0 != pixels || previous.1 != name {
                let features = icon::analyze(pixels.as_ref(), name.as_deref());
                previous = (pixels, name, features);
            }
            let mut features = previous.2.clone();
            // Compare normalized visible pixels, not GVariant formatting or unused icon names.
            let fingerprint = features.fingerprint.as_ref().map(|identity| {
                let mut hash = std::collections::hash_map::DefaultHasher::new();
                identity.hash(&mut hash);
                hash.finish()
            });
            if features.preview.is_none() {
                if let Some(name) = previous.1.as_deref() {
                    if theme_path.is_none() {
                        theme_path = Some(
                            instance
                                .read(&bus, true, "IconThemePath")
                                .await
                                .unwrap_or_default(),
                        );
                    }
                    features.preview = theme_cache
                        .read(name, theme_path.as_deref().unwrap_or_default())
                        .await;
                }
            }
            let status = status.and_then(|s| match s.as_str() {
                "NeedsAttention" => Some(true),
                "Passive" | "Active" => Some(false),
                _ => None,
            });
            if results
                .send(IconSample {
                    worker: tokio::task::id(),
                    key: key.clone(),
                    fingerprint,
                    status,
                    at: Instant::now(),
                    features,
                })
                .await
                .is_err()
            {
                break;
            }
        }
    });
    Tracked {
        detector: detector::Detector::default(),
        app,
        icon: detector::IconChanges::default(),
        sample,
        interval: Duration::from_millis(milliseconds),
        flashing: false,
        features: icon::Features::default(),
        last_observation: None,
        observed_flashing: false,
        observed_attention: None,
        next_sample: Instant::now() + Duration::from_millis(milliseconds),
        worker: AbortOnDrop(worker),
    }
}

fn active_apps(tracked: &HashMap<String, Tracked>) -> HashMap<String, App> {
    tracked
        .values()
        .filter(|t| t.active())
        .map(|t| (t.app.id.clone(), t.app.clone()))
        .collect()
}

async fn emit_transitions(
    previous: &mut HashMap<String, App>,
    tracked: &HashMap<String, Tracked>,
) -> Result<()> {
    let current = active_apps(tracked);
    for (id, app) in previous.iter() {
        if !current.contains_key(id) {
            emit("cleared", Some(app)).await?;
        }
    }
    for (id, app) in &current {
        if !previous.contains_key(id) {
            emit("attention", Some(app)).await?;
        }
    }
    *previous = current;
    Ok(())
}

#[derive(Serialize)]
struct Event<'a> {
    v: u8,
    kind: &'a str,
    timestamp_ms: u128,
    #[serde(skip_serializing_if = "Option::is_none")]
    app_id: Option<&'a str>,
    #[serde(skip_serializing_if = "Option::is_none")]
    app_name: Option<&'a str>,
    #[serde(skip_serializing_if = "Option::is_none")]
    apps: Option<&'a [AvailableApp]>,
    #[serde(skip_serializing_if = "Option::is_none")]
    icon: Option<Observation<'a>>,
}

async fn emit(kind: &str, app: Option<&App>) -> Result<()> {
    emit_event(kind, app, None, None).await
}

async fn emit_event(
    kind: &str,
    app: Option<&App>,
    apps: Option<&[AvailableApp]>,
    icon: Option<Observation<'_>>,
) -> Result<()> {
    let event = Event {
        v: 1,
        kind,
        timestamp_ms: SystemTime::now().duration_since(UNIX_EPOCH)?.as_millis(),
        app_id: app.map(|a| a.id.as_str()),
        app_name: app.map(|a| a.name.as_str()),
        apps,
        icon,
    };
    write_event(&event).await
}

#[derive(Serialize)]
struct Observation<'a> {
    instance_id: &'a str,
    #[serde(flatten)]
    features: &'a icon::Features,
    flashing: Option<bool>,
    attention: Option<bool>,
    removed: bool,
}

async fn emit_observation(
    key: &str,
    entry: &Tracked,
    attention: Option<bool>,
    removed: bool,
) -> Result<()> {
    let icon = Observation {
        instance_id: key,
        features: &entry.features,
        flashing: entry.features.fingerprint.as_ref().map(|_| entry.flashing),
        attention,
        removed,
    };
    emit_event("heartbeat", Some(&entry.app), None, Some(icon)).await
}

async fn write_event(event: &impl Serialize) -> Result<()> {
    let mut bytes = serde_json::to_vec(event)?;
    bytes.push(b'\n');
    // Backpressure is bounded by a deadline; SSH loss cannot grow an event queue.
    timeout(Duration::from_secs(5), async {
        let mut out = tokio::io::stdout();
        out.write_all(&bytes).await?;
        out.flush().await
    })
    .await
    .context("event output stalled")??;
    Ok(())
}

fn pulse_sender(message: &zbus::Message) -> Option<String> {
    let header = message.header();
    match header.member()?.as_str() {
        "NewIcon" | "NewStatus" | "NewAttentionIcon" => Some(instance_key(
            header.sender()?.as_str(),
            header.path()?.as_str(),
        )),
        _ => None,
    }
}

fn config() -> Result<(Config, bool)> {
    let mut cfg = Config {
        apps: adapters::builtin_apps(),
        sample_intervals: HashMap::new(),
    };
    let mut demo = false;
    let mut args = std::env::args().skip(1);
    while let Some(arg) = args.next() {
        match arg.as_str() {
            "--sample-intervals" => {
                cfg.sample_intervals = serde_json::from_str(
                    &args
                        .next()
                        .context("--sample-intervals needs a JSON object")?,
                )?;
            }
            "--config" => {
                let custom: Config = serde_json::from_str(&std::fs::read_to_string(
                    args.next().context("--config needs a path")?,
                )?)?;
                let mut custom_ids = std::collections::HashSet::new();
                if custom.apps.iter().any(|a| !custom_ids.insert(&a.id)) {
                    bail!("duplicate app configuration");
                }
                for app in custom.apps {
                    cfg.apps.retain(|a| a.id != app.id);
                    cfg.apps.push(app);
                }
                cfg.sample_intervals.extend(custom.sample_intervals);
            }
            "--demo" => demo = true,
            "--version" => {
                println!("vmnotify-agent {}", env!("CARGO_PKG_VERSION"));
                std::process::exit(0);
            }
            "--help" => {
                println!("vmnotify-agent [--config FILE] [--sample-intervals JSON] [--demo]\nSample intervals map app IDs to milliseconds (250..60000, step 250). Run as the logged-in Linux desktop user. Emits JSON Lines on stdout.");
                std::process::exit(0);
            }
            _ => bail!("unknown argument: {arg}"),
        }
    }
    if cfg.apps.is_empty() || cfg.apps.len() > 64 {
        bail!("configure 1..64 apps");
    }
    if cfg.sample_intervals.len() > 64
        || cfg.sample_intervals.iter().any(|(id, ms)| {
            id.is_empty()
                || id.len() > 64
                || !id
                    .bytes()
                    .all(|b| b.is_ascii_alphanumeric() || b"-_.".contains(&b))
                || !(250..=60000).contains(ms)
                || ms % 250 != 0
        })
    {
        bail!("invalid sample intervals");
    }
    let mut ids = std::collections::HashSet::new();
    for app in &cfg.apps {
        if app.id.is_empty()
            || app.id.len() > 64
            || !app
                .id
                .bytes()
                .all(|b| b.is_ascii_alphanumeric() || b"-_.".contains(&b))
            || app.name.is_empty()
            || app.name.chars().count() > 64
            || app.name.chars().any(char::is_control)
            || app.process.is_empty()
            || app.process.len() > 15
            || !ids.insert(&app.id)
        {
            bail!("invalid or duplicate app configuration");
        }
    }
    Ok((cfg, demo))
}

async fn run(cfg: Config, demo: bool) -> Result<()> {
    if demo {
        emit("ready", None).await?;
        let inventory = adapters::inventory(&cfg.apps, |_| true);
        emit_event("apps", None, Some(&inventory), None).await?;
        emit("attention", cfg.apps.first()).await?;
        emit("cleared", cfg.apps.first()).await?;
        return Ok(());
    }
    #[cfg(not(target_os = "linux"))]
    bail!("live monitoring requires Linux; use --demo for protocol testing");
    #[cfg(target_os = "linux")]
    monitor(cfg).await
}

#[cfg_attr(not(target_os = "linux"), allow(dead_code))]
async fn shutdown_signal() -> Result<()> {
    #[cfg(target_os = "linux")]
    {
        let mut terminate =
            tokio::signal::unix::signal(tokio::signal::unix::SignalKind::terminate())?;
        tokio::select! {
            result = tokio::signal::ctrl_c() => result?,
            _ = terminate.recv() => {},
        }
    }
    #[cfg(not(target_os = "linux"))]
    tokio::signal::ctrl_c().await?;
    Ok(())
}

#[cfg_attr(not(target_os = "linux"), allow(dead_code))]
async fn monitor(cfg: Config) -> Result<()> {
    let bus = timeout(
        Duration::from_secs(3),
        zbus::connection::Builder::session()?
            .method_timeout(Duration::from_secs(3))
            .build(),
    )
    .await??;
    let signals = MatchRule::builder()
        .msg_type(zbus::message::Type::Signal)
        .interface(discovery::ITEM)?
        .build();
    let mut lines = timeout(
        Duration::from_secs(3),
        MessageStream::for_match_rule(signals, &bus, Some(64)),
    )
    .await??;
    let mut tracked: HashMap<String, Tracked> = HashMap::new();
    // Discovery performs IPC independently: slow applications cannot block event reads or heartbeats.
    let (discovery_tx, mut discovery_rx) = tokio::sync::watch::channel(None);
    let discovery_bus = bus.clone();
    let apps = cfg.apps.clone();
    let discovery = tokio::spawn(async move {
        loop {
            let result =
                match timeout(Duration::from_secs(12), discover(&discovery_bus, &apps)).await {
                    Ok(result) => result.map_err(|e| format!("{e:#}")),
                    Err(_) => Err("application discovery timed out".to_owned()),
                };
            if discovery_tx.send(Some(result)).is_err() {
                break;
            }
            tokio::time::sleep(Duration::from_secs(5)).await;
        }
    });
    let _discovery = AbortOnDrop(discovery);
    let (icon_tx, mut icon_rx) = tokio::sync::mpsc::channel::<IconSample>(64);
    let mut tick = interval(Duration::from_millis(250));
    tick.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Skip);
    let mut heartbeat = interval(Duration::from_secs(15));
    let mut discovery_failed = false;
    let mut previous_active = HashMap::new();
    let mut previous_inventory: Option<Vec<AvailableApp>> = None;
    let shutdown = shutdown_signal();
    tokio::pin!(shutdown);
    emit("ready", None).await?;
    loop {
        tokio::select! {
            result = &mut shutdown => { result?; break; },
            line = lines.next() => {
                let line = line.context("D-Bus signal stream ended")??;
                if let Some(entry) = pulse_sender(&line).and_then(|s| tracked.get_mut(&s)) {
                    // Coalesce redraw requests; sampling must not block heartbeats.
                    entry.request_sample(Instant::now());
                }
                continue;
            }
            Some(sample) = icon_rx.recv() => {
                if let Some(entry) = tracked.get_mut(&sample.key).filter(|t| t.worker.0.id() == sample.worker) {
                    let was_active = entry.active();
                    if entry.detector.tick(sample.at) { entry.flashing = false; }
                    if let Some(fingerprint) = sample.fingerprint {
                        if entry.icon.repeated_change(fingerprint, sample.at) && entry.detector.pulse(sample.at) { entry.flashing = true; }
                    } else {
                        entry.icon = detector::IconChanges::default();
                        entry.detector = detector::Detector::default();
                        entry.flashing = false;
                    }
                    let changed = entry.features != sample.features || entry.observed_flashing != entry.flashing
                        || entry.observed_attention != sample.status;
                    entry.features = sample.features;
                    if changed || entry.interval >= Duration::from_secs(1)
                        || entry.last_observation.is_none_or(|last| sample.at.duration_since(last) >= Duration::from_secs(1)) {
                        emit_observation(&sample.key, entry, sample.status, false).await?;
                        entry.last_observation = Some(sample.at);
                        entry.observed_flashing = entry.flashing;
                        entry.observed_attention = sample.status;
                    }
                    if entry.active() == was_active { continue; }
                }
            }
            changed = discovery_rx.changed() => {
                changed.context("discovery worker stopped")?;
                let result = discovery_rx.borrow_and_update().clone().context("empty discovery result")?;
                match result {
                    Ok(found) => {
                        if discovery_failed { emit("ready", None).await?; }
                        discovery_failed = false;
                        for (key, entry) in &tracked {
                            if !found.contains_key(key) { emit_observation(key, entry, None, true).await?; }
                        }
                        tracked.retain(|key, _| found.contains_key(key));
                        for (key, instance) in found { tracked.entry(key.clone()).or_insert_with(|| {
                            let ms = *cfg.sample_intervals.get(&instance.app.id).unwrap_or(&250);
                            track(bus.clone(), ms, instance, key, icon_tx.clone())
                        }); }
                    }
                    Err(err) => {
                        if !discovery_failed { eprintln!("discovery unavailable: {err:#}"); emit("degraded", None).await?; }
                        discovery_failed = true;
                        tracked.clear();
                    }
                }
                let available = adapters::live_inventory(&cfg.apps, tracked.values().map(|t| &t.app));
                if previous_inventory.as_ref() != Some(&available) {
                    emit_event("apps", None, Some(&available), None).await?;
                    previous_inventory = Some(available);
                }
            }
            _ = tick.tick(), if !tracked.is_empty() => {
                let mut changed = false;
                for entry in tracked.values_mut() {
                    let was_active = entry.active();
                    if entry.detector.tick(Instant::now()) { entry.flashing = false; }
                    changed |= entry.active() != was_active;
                    entry.request_sample(Instant::now());
                }
                if !changed { continue; }
            }
            _ = heartbeat.tick() => {emit("heartbeat", None).await?; continue;},
        }
        emit_transitions(&mut previous_active, &tracked).await?;
    }
    Ok(())
}

#[tokio::main(flavor = "current_thread")]
async fn main() -> Result<()> {
    let (cfg, demo) = config()?;
    #[cfg(target_os = "linux")]
    if std::env::var_os("DBUS_SESSION_BUS_ADDRESS").is_none() {
        use std::os::unix::fs::MetadataExt;
        let uid = std::fs::metadata("/proc/self")?.uid();
        std::env::set_var(
            "DBUS_SESSION_BUS_ADDRESS",
            format!("unix:path=/run/user/{uid}/bus"),
        );
    }
    run(cfg, demo).await
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn parse_only_icon_signals() {
        let signal = |name: &'static str| {
            zbus::Message::signal("/StatusNotifierItem", discovery::ITEM, name)
                .unwrap()
                .sender(":1.312")
                .unwrap()
                .build(&())
                .unwrap()
        };
        assert_eq!(
            pulse_sender(&signal("NewIcon")),
            Some(":1.312/StatusNotifierItem".into())
        );
        assert_eq!(pulse_sender(&signal("NewTitle")), None);
    }
}
