# MCR Fan Control

轻量级原生 Windows 风扇转速与温控策略控制软件，专为 **机械革命无界 15 Pro（`WUJIE15 Series-HPT` / `ITE IT5570` EC）** 等同方/宝龙达平台设计。

## 核心特性

- **双风扇独立硬件 PWM 直控**（基于签名内核驱动 [PawnIO](https://pawnio.eu/) + 官方 `LpcIO.bin` 模块）
  - 直接访问 `ITE IT5570`（`0x4E/0x4F`）：`DCR2 (0x1804)` 控制风扇 1，`DCR3 (0x1805)` 控制风扇 2
  - 支持 **`1%` 步进** 双风扇独立滑块，也支持一键同步联动
  - 「自定义曲线」与「固定转速」直控模式下 **100% 即硬件最高转速**：IT5570 `DCR` 为 7 位寄存器（0–127），0–100% 线性映射到 DCR 0–127（实测最高约 6500+ RPM）；非零下限 13% 防止堵转
  - 「狂暴 / 均衡 / 静音 / 自动 (EC)」仍交由 EC 固件（WMI `0x08` 三档）控制，不会超过 EC 自身转速上限
  - 内置高频后台保活线程压制 EC 自动覆盖；退出、崩溃或切回「自动 (EC)」时自动释放控制权，天然防过热、防死锁
- **WMI 回退支持**（`root\wmi` → `MICommonInterface`）：在未安装 PawnIO 时可回退为 3 档固件模式控制与转速读取
- **交互式温控边界曲线编辑器**
  - 左键拖动控制点、点击空白处加点、右键删点
  - 支持 **启转温度阈值（低温停转）**、**温度滞回**、**升/降速延时**、**高温保护阈值**
  - 内置「静音 / 均衡 / 激进」三套预设
  - **曲线文件保存 / 载入**：JSON 格式含双风扇曲线与温控策略参数，默认保存在 `文档\MCR Fan Control\Curves`（可另选路径）；载入后先在编辑器叠加**预览虚线**并显示当前温度下的目标转速，可选择「同时应用温控策略」，点「应用」才生效、点「取消」放弃；非法文件校验拒绝
- **现代化原生 UI**
  - 无边框自定义标题栏、重绘滑块与滚动条
  - 支持 **浅色 / 深色 / 跟随系统** 主题动态切换
  - 支持最小化到系统托盘（悬停显示实时温度与双风扇 RPM）
- **自检与诊断 CLI**
  - `McrFanControl.exe --self-test` — 自动化验证温度、WMI、IT5570 EC、曲线算法与配置读写
  - `McrFanControl.exe --ec-probe` — 只读探测 Super I/O 与 EC 芯片型号
  - `McrFanControl.exe --ec-dump` — 只读导出 256 字节标准 ACPI EC RAM
  - `McrFanControl.exe --ec-trace` — 追踪 EC 对 `DCR2/DCR3` 的覆盖周期

## 运行要求

- Windows 10 / 11 (x64)
- 管理员权限（程序已配置 UAC 清单）
- 启用 **IT5570 直接 PWM 控制** 需提前安装 [PawnIO](https://pawnio.eu/)（`winget install namazso.PawnIO`）

## 从源码构建

```powershell
# 构建 Release 版本
dotnet build McrFanControl/McrFanControl.csproj -c Release

# 发布精简版（依赖目标电脑已安装 .NET 11 Desktop Runtime）
dotnet publish McrFanControl/McrFanControl.csproj -c Release -r win-x64 --self-contained false -o publish

# 如需打包完整运行时（自包含版，体积较大）
# dotnet publish McrFanControl/McrFanControl.csproj -c Release -r win-x64 --self-contained true -o publish
```

## 开源许可与致谢

- 本项目基于 [MIT License](LICENSE) 开源。
- `Assets/LpcIO.bin`、`Assets/LpcACPIEC.bin`、`Assets/IsaBridgeEC.bin` 来自 [namazso/PawnIO.Modules](https://github.com/namazso/PawnIO.Modules)（LGPL-2.1-or-later）。

> **免责声明**：本软件直接读写笔记本 EC 硬件寄存器，使用前请确认硬件兼容性并保留合理的高温保护阈值。作者不对因不当配置导致的硬件损坏承担责任。
