# VMNotify

[![English (current)](https://img.shields.io/badge/English-8C2F39?style=flat-square)](README.md) [![简体中文 (available)](https://img.shields.io/badge/%E7%AE%80%E4%BD%93%E4%B8%AD%E6%96%87-555555?style=flat-square)](README.zh-CN.md)

**VMNotify** shows alerts from your Linux virtual machine on Windows. When a chat app’s tray icon starts flashing, for example, you get a Windows notification without having to switch to the VM.

VMNotify works with apps that share their tray icon or status with the Linux desktop. It doesn’t read your messages.

[Download VMNotify](https://github.com/Aegyce/VMNotify/releases/latest) · [Development guide](docs/development.md)

## Installation

1. On Windows, enable **OpenSSH Client** and install [.NET Desktop Runtime 10](https://dotnet.microsoft.com/download/dotnet/10.0) for your PC (x64, ARM64, or x86).
2. Run the VMNotify installer for the same architecture.

## Quick Start

1. Sign in to the Linux desktop (x64 or ARM64). From Windows, make sure you can log in to the same account with an SSH key.
2. In VMNotify, open **虚拟机配置** (VM settings). Enter the VM’s address, your Linux username, and the SSH port (usually 22).
3. Click **保存并连接** (Save and connect). If prompted, verify the host fingerprint before clicking **信任并连接** (Trust and connect). VMNotify installs or updates the Linux agent automatically.
4. Start the apps in the VM. Open **应用管理** (Apps) and select the ones you want alerts from. None are selected by default.

Closing the window keeps VMNotify running in the Windows system tray. Right-click its icon to connect or disconnect.
