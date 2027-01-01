use crate::{
    adapters::{automatic_app, App},
    icon::Pixmaps,
};
use anyhow::{ensure, Result};
use serde::de::DeserializeOwned;
use std::{collections::HashMap, time::Duration};
use tokio::time::timeout;
use zbus::{
    fdo::DBusProxy,
    zvariant::{as_value, Type},
    Connection,
};
pub const ITEM: &str = "org.kde.StatusNotifierItem";

#[derive(Clone)]
pub struct Instance {
    pub app: App,
    pub owner: String,
    pub path: String,
    pub pixels: bool,
    pub icon_name: bool,
    pub status: bool,
}

pub fn instance_key(owner: &str, path: &str) -> String {
    format!("{owner}{path}")
}

pub fn address(item: &str) -> Option<(&str, &str)> {
    let (service, path) = item
        .find('/')
        .map_or((item, "/StatusNotifierItem"), |i| item.split_at(i));
    if service.is_empty() || !path.starts_with('/') {
        return None;
    }
    Some((service, path))
}

async fn property_body(
    bus: &Connection,
    owner: &str,
    path: &str,
    interface: &str,
    name: &str,
) -> Result<zbus::message::Body> {
    let reply = bus
        .call_method(
            Some(owner),
            path,
            Some("org.freedesktop.DBus.Properties"),
            "Get",
            &(interface, name),
        )
        .await?;
    let body = reply.body();
    ensure!(
        body.len() <= 1024 * 1024,
        "D-Bus response exceeds size limit"
    );
    Ok(body)
}

async fn get<T: Type + DeserializeOwned>(
    bus: &Connection,
    owner: &str,
    path: &str,
    interface: &str,
    name: &str,
) -> Result<T> {
    let body = property_body(bus, owner, path, interface, name).await?;
    Ok(body.deserialize::<as_value::Deserialize<T>>()?.0)
}

// Keep the same source selection as the 1 MiB text limit. A byte occupied
// six characters in the old array notation; large theme icons must still use IconName.
pub async fn pixmaps(bus: &Connection, owner: &str, path: &str) -> Result<Pixmaps> {
    let body = property_body(bus, owner, path, ITEM, "IconPixmap").await?;
    // Borrow each byte array from the reply. Discard oversized inputs before copying.
    let images = body
        .deserialize::<as_value::Deserialize<Vec<(i32, i32, &[u8])>>>()?
        .0;
    let size = images.iter().fold(11, |size, (w, h, data)| {
        size + 8 + w.to_string().len() + h.to_string().len() + 6 * data.len()
    });
    ensure!(size <= 1024 * 1024, "IconPixmap exceeds sampling budget");
    Ok(images
        .into_iter()
        .map(|(w, h, data)| (w, h, data.to_vec()))
        .collect())
}

impl Instance {
    pub async fn read(&self, bus: &Connection, enabled: bool, name: &str) -> Option<String> {
        if !enabled {
            return None;
        }
        get(bus, &self.owner, &self.path, ITEM, name).await.ok()
    }
}

async fn probe(bus: &Connection, item: &str, apps: &[App]) -> Option<Instance> {
    let (service, path) = address(item)?;
    let dbus = DBusProxy::new(bus).await.ok()?;
    let owner = dbus.get_name_owner(service.try_into().ok()?).await.ok()?;
    let pid = dbus
        .get_connection_unix_process_id(owner.as_ref().into())
        .await
        .ok()?;
    let owner = owner.to_string();
    let comm = std::fs::read_to_string(format!("/proc/{pid}/comm")).ok()?;
    let comm = comm.trim();
    let (pixels, icon_name, status, id) = tokio::join!(
        pixmaps(bus, &owner, path),
        get::<String>(bus, &owner, path, ITEM, "IconName"),
        get::<String>(bus, &owner, path, ITEM, "Status"),
        get::<String>(bus, &owner, path, ITEM, "Id")
    );
    let reads_pixels = pixels.is_ok();
    let reads_name = icon_name.is_ok();
    let pixels = pixels.is_ok_and(|p| !p.is_empty());
    let icon_name = icon_name.is_ok_and(|s| !s.is_empty());
    let status =
        status.is_ok_and(|s| matches!(s.as_str(), "Passive" | "Active" | "NeedsAttention"));
    if !pixels && !icon_name && !status {
        return None;
    }
    let app = apps
        .iter()
        .find(|a| a.process == comm)
        .cloned()
        .unwrap_or_else(|| {
            let executable = std::fs::read_link(format!("/proc/{pid}/exe"))
                .ok()
                .map(|p| {
                    p.to_string_lossy()
                        .trim_end_matches(" (deleted)")
                        .to_owned()
                })
                .unwrap_or_default();
            let name = id
                .ok()
                .filter(|s| !s.trim().is_empty())
                .unwrap_or_else(|| comm.into());
            automatic_app(&executable, comm, &name)
        });
    Some(Instance {
        app,
        owner,
        path: path.into(),
        pixels: reads_pixels,
        icon_name: reads_name,
        status,
    })
}

pub async fn discover(bus: &Connection, apps: &[App]) -> Result<HashMap<String, Instance>> {
    use futures_util::{stream, StreamExt};
    let watcher = "org.kde.StatusNotifierWatcher";
    let items: Vec<String> = get(
        bus,
        watcher,
        "/StatusNotifierWatcher",
        watcher,
        "RegisteredStatusNotifierItems",
    )
    .await?;
    let mut probes = stream::iter(items.into_iter().take(64))
        .map(|item| async move {
            timeout(Duration::from_secs(10), probe(bus, &item, apps))
                .await
                .ok()
                .flatten()
        })
        .buffer_unordered(64);
    let mut found = HashMap::new();
    while let Some(result) = probes.next().await {
        if let Some(instance) = result {
            found.insert(instance_key(&instance.owner, &instance.path), instance);
        }
    }
    Ok(found)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn handles_service_only_and_custom_paths() {
        assert_eq!(address(":1.4"), Some((":1.4", "/StatusNotifierItem")));
        assert_eq!(address(":1.4/custom/icon"), Some((":1.4", "/custom/icon")));
        assert_ne!(instance_key(":1.4", "/one"), instance_key(":1.4", "/two"));
    }
    #[test]
    fn identity_survives_restart_and_inventory_deduplicates_instances() {
        let first = automatic_app("/opt/chat/app", "chat", "Chat");
        let second = automatic_app("/opt/chat/app", "chat", "Different title");
        assert_eq!(first.id, second.id);
        assert_ne!(first.id, automatic_app("/opt/other/app", "chat", "Chat").id);
        let list = crate::adapters::live_inventory(&[], [&first, &second].into_iter());
        assert_eq!(list.len(), 1);
        assert!(list[0].running);
        assert!(!list[0].verified);
    }
}
