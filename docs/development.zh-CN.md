# VMNotify 开发说明

[![简体中文（当前）](https://img.shields.io/badge/%E7%AE%80%E4%BD%93%E4%B8%AD%E6%96%87-8C2F39?style=flat-square)](development.zh-CN.md) [![English (available)](https://img.shields.io/badge/English-555555?style=flat-square)](development.md)

以下命令都在仓库根目录运行。

## Windows 客户端

在 Windows 上安装 .NET 10 SDK，打开 PowerShell 7。最后一条命令会把界面截图和布局检查结果保存到 `artifacts/preview`。

```powershell
dotnet build windows/VMNotify -c Release
dotnet run --project windows/VMNotify.Tests -c Release
dotnet run --project windows/VMNotify -c Release -- --preview "$PWD\artifacts\preview"
```

[Windows 客户端](../windows/VMNotify) 通过 SSH 启动 Linux 采集端。[Receiver.cs](../windows/VMNotify/Receiver.cs) 读取采集端输出，按[通知规则](../windows/VMNotify.Core/NotificationRule.cs)判断是否提醒。

直接用 `dotnet build` 编译的客户端不含采集端。连接前，请在虚拟机上安装采集端，或将打包生成的 `linux-agent` 目录复制到 `VMNotify.exe` 所在目录，让客户端自动部署。

## Linux 采集端

使用稳定版 Rust，并安装 rustfmt 和 Clippy。最后一条命令会输出示例事件，无需连接桌面。

```sh
cargo fmt --all -- --check
cargo clippy --workspace --all-targets --locked -- -D warnings
cargo test --workspace --locked
cargo run --locked --release -- --demo
```

要查看实际采集结果，在 Linux 桌面打开终端，运行 `./target/release/vmnotify-agent`。采集端通过 D-Bus 读取托盘图标，每行输出一个 JSON 对象。[discovery.rs](../agent/src/discovery.rs) 负责发现应用，[detector.rs](../agent/src/detector.rs) 负责判断图标是否持续闪烁。

## 生成安装包

[GitHub Actions](../.github/workflows/build.yml) 会构建两种 Linux 架构的采集端。在本地打包时，从同一次构建下载两个以 `bundled-agent-` 开头的压缩包，按下列目录结构解压。

```text
artifacts/bundled-agents/
  bundled-agent-x86_64-unknown-linux-musl/vmnotify-agent
  bundled-agent-aarch64-unknown-linux-musl/vmnotify-agent
```

在 Windows 上运行打包脚本，把示例路径换成 Inno Setup 7.1 编译器的实际路径。

```powershell
./scripts/package-windows.ps1 -Iscc 'C:\path\to\ISCC.exe'
```

脚本会在 `artifacts/` 下生成三个 Windows 安装程序和校验文件 `SHA256SUMS-windows.txt`。只打包 x64 版时，加上 `-Architectures x64` 即可。每个安装程序都包含两种 Linux 架构的采集端。

## 发布版本

1. 递增 [windows/VERSION](../windows/VERSION) 中的 Windows 版本号，使用 `1.2` 这样的两段式版本号。如果改动了 Linux 采集端，还要递增 [agent/Cargo.toml](../agent/Cargo.toml) 中的版本号，并更新 [Cargo.lock](../Cargo.lock)。
2. 在 [CHANGELOG.md](../CHANGELOG.md) 顶部按现有格式写明两个版本号和更新内容。运行 `./scripts/release-notes.ps1 -OutputPath "$PWD/release-notes.md"` 预览发布说明。
3. 将改动推送或合并到 `main`。GitHub Actions 会运行测试，校验安装包并发布新版本。已发布的版本不会被覆盖。

[返回项目首页](../README.zh-CN.md) · [运行时不变量与性能验证](invariants.md) · [系统集成](system-integrations.md) · [工作日日历](china-work-calendar.md)
