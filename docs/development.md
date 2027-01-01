# Developing VMNotify

[![English (current)](https://img.shields.io/badge/English-8C2F39?style=flat-square)](development.md) [![简体中文 (available)](https://img.shields.io/badge/%E7%AE%80%E4%BD%93%E4%B8%AD%E6%96%87-555555?style=flat-square)](development.zh-CN.md)

Run the commands below from the repository root.

## Windows app

Install the .NET 10 SDK on Windows and open PowerShell 7. The last command saves screenshots and layout checks in `artifacts/preview`.

```powershell
dotnet build windows/VMNotify -c Release
dotnet run --project windows/VMNotify.Tests -c Release
dotnet run --project windows/VMNotify -c Release -- --preview "$PWD\artifacts\preview"
```

The [Windows app](../windows/VMNotify) starts the Linux agent over SSH. [Receiver.cs](../windows/VMNotify/Receiver.cs) reads its output and applies the [notification rules](../windows/VMNotify.Core/NotificationRule.cs).

`dotnet build` leaves out the Linux agent. Before connecting, install the agent on the VM or copy the `linux-agent` folder from a packaged build next to `VMNotify.exe` so the app can install it for you.

## Linux agent

Use stable Rust with rustfmt and Clippy. The demo prints sample events without connecting to a desktop.

```sh
cargo fmt --all -- --check
cargo clippy --workspace --all-targets --locked -- -D warnings
cargo test --workspace --locked
cargo run --locked --release -- --demo
```

To try live monitoring, run `./target/release/vmnotify-agent` in a terminal on the Linux desktop. The agent reads tray icons over D-Bus and writes one JSON object per line. See [discovery.rs](../agent/src/discovery.rs) for app discovery and [detector.rs](../agent/src/detector.rs) for flash detection.

## Build the installers

[GitHub Actions](../.github/workflows/build.yml) builds the agent for both Linux architectures. For a local build, download the two `bundled-agent-*` artifacts from the same run and extract them into these folders.

```text
artifacts/bundled-agents/
  bundled-agent-x86_64-unknown-linux-musl/vmnotify-agent
  bundled-agent-aarch64-unknown-linux-musl/vmnotify-agent
```

On Windows, pass the path to the Inno Setup 7.1 compiler to the packaging script.

```powershell
./scripts/package-windows.ps1 -Iscc 'C:\path\to\ISCC.exe'
```

The script writes three Windows installers and `SHA256SUMS-windows.txt` to `artifacts/`. For a single installer, add `-Architectures x64`. Each installer includes both Linux agents.

## Publish a release

1. Increase the Windows version in [windows/VERSION](../windows/VERSION). Use two numbers, such as `1.2`. If the Linux agent changed, also increase its version in [agent/Cargo.toml](../agent/Cargo.toml) and update [Cargo.lock](../Cargo.lock).
2. Add a section to [CHANGELOG.md](../CHANGELOG.md) using both version numbers. Run `./scripts/release-notes.ps1 -OutputPath "$PWD/release-notes.md"` to preview the release notes.
3. Push or merge the change to `main`. GitHub Actions runs the tests, checks the installers and publishes the release. A published version is never overwritten.

[Back to VMNotify](../README.md) · [Test results and performance measurements (Chinese)](invariants.md)
