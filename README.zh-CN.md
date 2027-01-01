# VMNotify

[![简体中文（当前）](https://img.shields.io/badge/%E7%AE%80%E4%BD%93%E4%B8%AD%E6%96%87-8C2F39?style=flat-square)](README.zh-CN.md) [![English (available)](https://img.shields.io/badge/English-555555?style=flat-square)](README.md)

**VMNotify** 把 Linux 虚拟机里的应用提醒转发到 Windows。比如，聊天软件的托盘图标开始闪烁时，Windows 就会弹出通知，你不用切换到虚拟机查看。

VMNotify 只支持能向 Linux 桌面提供托盘图标或状态的应用，不读取消息内容。

[下载 VMNotify](https://github.com/Aegyce/VMNotify/releases/latest) · [开发说明](docs/development.zh-CN.md)

## 安装

1. 在 Windows 上启用 **OpenSSH 客户端**，按电脑架构（x64、ARM64 或 x86）安装 [.NET 桌面运行时 10](https://dotnet.microsoft.com/download/dotnet/10.0)。
2. 下载并运行与电脑架构对应的 VMNotify 安装程序。

## 快速开始

1. 登录 Linux 虚拟机（x64 或 ARM64）的桌面，确认能从 Windows 用 SSH 密钥登录同一个账户。
2. 打开 VMNotify 的「虚拟机配置」，填写虚拟机地址、Linux 用户名和 SSH 端口（通常为 22）。
3. 点击「保存并连接」。如果弹出主机指纹，核对无误后点击「信任并连接」。VMNotify 会自动安装或更新 Linux 采集端。
4. 在虚拟机里打开应用，再到「应用管理」勾选需要提醒的应用。默认不勾选任何应用。

关闭窗口后，VMNotify 会继续在 Windows 系统托盘中运行。右键点击托盘图标即可连接或断开虚拟机。
