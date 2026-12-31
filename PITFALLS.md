# 踩坑与硬件适配记录（PITFALLS）

本文档记录在 **机械革命无界 15 Pro（`MECHREVO WUJIE15 PRO` / 主板 `WUJIE15 Series-HPT` / BIOS `T153_HPT_V03` / `AMD Ryzen 7 8845HS`）** 上开发与调试风扇控制工具时遇到的真实问题、根因与解决方案。

---

## 1. WMI（`MICommonInterface`）不开放手动 PWM 写入

- **现象**：调用 `root\wmi` → `MICommonInterface.MiInterface` 写入 `0x14`（手动/强冷开关）或 `0x15`（PWM 占空比）时，即使在插电状态（`BatteryStatus = 2`），固件也统一返回 **`0xE0`**。
- **验证方式**：
  1. 实机 WMI 探测：仅 `0x0D`（只读双风扇 RPM）和 `0x08`（3 档模式 `0/1/2`，写 `3` 会被钳制回 `2`）返回 `0x80`。
  2. 导出并解析本机 ACPI `DSDT` + `SSD3`（`WMAA` 方法）：固件代码里风扇相关符号仅包含 `F1HI/F1LO/F2HI/F2LO`（只读）和 `ITSM`（`0xE4`，3 档读写），**完全未实现手动 PWM 命令**。
  3. 反查宝龙达官方 OSD（`BLDFnHotkeyUtility.exe`）：同样只使用 `WMISystemPerMode`（`0=均衡 / 1=性能 / 2=静音`）与 `CPUFanSpeed`。
- **结论**：单纯通过 WMI 无法实现 1%–100% 独立调速，必须通过签名驱动 **PawnIO** 直接访问 EC 硬件寄存器。

---

## 2. 传统 ACPI EC 端口（`0x62`/`0x66`）超时与标准 RAM 无 PWM 寄存器

- **现象**：使用 `PawnIO` + `LpcACPIEC.bin` 读取 `0x00–0xFF` 容易触发等待超时，需要清残留 `OBF` 并重试。
- **实测结果**：成功导出 256 字节标准 EC RAM（与 DSDT `ECF2` 映射一致：`0x9B/0x9C` = Fan1、`0x9D/0x9E` = Fan2、`0xE4` = `ITSM`、`0x1A–0x1E` = `TSR*`、`0xB0` = 电池型号 `AEC667176-4S1P`），但在 `0x00–0xFF` 内 **没有可写的风扇 PWM 占空比或手动接管标志位**。
- **解决**：改用 `LpcIO.bin` 通过 **Super I/O（Slot 1: `0x4E/0x4F`）** 的 `I2EC` 间接通道访问 **`ITE IT5570`（`ChipID=0x5570, Rev=0x07`）** 的内部硬件寄存器与 XRAM（无超时、速度更快）。

---

## 3. `IT5570` 的 PWM 周期满量程不是 `255`，且风扇 1/2 寄存器顺序与 WMI 相反

- **现象**：
  - 按 `0–255` 写入 PWM 会导致比例错误。
  - 拖动滑块 1 时，实际变化的是界面上方的风扇 2 转速。
- **根因**：
  - `CTR0`（`0x1801`）值为 **`0x3F`（`63`）**，才是 `DCR` 的真实满量程。
  - 本机 `0x049B..0x049C` / `0x049D..0x049E` 的 RPM 顺序与 `DCR2 (0x1804)` / `DCR3 (0x1805)` 映射相反。
- **解决**（[IteEcService.cs](McrFanControl/Services/IteEcService.cs)）：
  - `AddrFan1Dcr = 0x1805`（`DCR3`）↔ `0x049B..0x049C`
  - `AddrFan2Dcr = 0x1804`（`DCR2`）↔ `0x049D..0x049E`
  - 按 `percent * PwmMax / 100.0`（`PwmMax = CTR0`）换算原始占空比。

---

## 4. EC 固件会定时覆盖 `DCR2/DCR3`，导致风扇“转一下停一下”

- **现象**：手动设置 `100%` 后，风扇会间歇性提速又停转。
- **实测追踪**（`--ec-trace`）：
  - 写入 `0x3F (63)` 后 `+100ms` 即被 EC 固件清回 `0x00`。
  - 写入 `0x3A (58)` 在 `+100ms` 仍保持，到 `+200ms` 被清回 `0x00`。
- **扩展 RAM 排查**（`--ec-xram-scan`）：
  - `0x0500–0x051F` 为键盘/LED 矩阵表，**不可触碰**。
  - `0x0700–0x07FF` 全为 `0`，未使用同方常见的 `0x07xx` 风扇开关位。
- **解决**：使用独立后台保活线程周期性刷新 `DCR2/DCR3`。退出、崩溃或切回「自动 (EC)」时停止线程，EC 会在约 200ms 内自动接管（天然防过热、防死锁）。

---

## 5. 无互斥锁 + `8ms (Highest)` 高频保活导致 PS/2 键盘代码 10 超时

- **现象**：笔记本内置 **`PS/2 标准键盘`（`ACPI\FUJ7401`）** 失灵，设备管理器报 **代码 10（`STATUS_IO_TIMEOUT` / `0xC00000B5`）**；系统日志连续出现 **`ACPI Event 15`**（EC 返回未请求数据）。在 BIOS 内键盘可用，**重置 BIOS 后彻底恢复**。
- **根因**：`IteEcService` 的 `I2EC` 读写未与 Windows `ACPI.sys` 同步，加上 `8ms` + `ThreadPriority.Highest` 过于激进，导致 EC 内部 PS/2 控制器状态失步。
- **解决**：
  - 在所有 `I2EC` 读写外层统一获取 **`Global\Access_EC` 互斥锁**。
  - 保活线程降为 `ThreadPriority.Normal`，间隔设为 **`30ms`**（在降低总线抢占风险与避免风扇脉冲之间取平衡）。

---

## 6. BIOS 的 `MSAcpi_ThermalZoneTemperature`（`TZ01_0`）温度卡死在 `50.1°C`

- **现象**：UI 显示的 CPU 温度长期固定在 `50.1°C`，不随负载变化。
- **解决**（优先级从高到低）：
  1. **`AMD Tctl`**（[AmdTctlService.cs](McrFanControl/Services/AmdTctlService.cs) + PawnIO `AMDFamily17.bin` 读取 `SMN 0x00059800` `THM_TCON_CUR_TMP`）—— 真实 CPU 核心/封装温度，与 HWiNFO64 / `k10temp` 同源。
  2. **`EC TSR4/TSR6/TSR8`**（`0x041A` / `0x041C` / `0x041E`）—— EC 实时热敏传感器回退。
  3. **`WMI TZ01_0`** —— 无 PawnIO 时的兜底。

---

## 7. UI 拖动滑块与曲线严重卡顿

- **现象**：拖动百分比滑块、策略滑块或曲线控制点时界面明显顿挫。
- **根因**：拖动事件在 UI 主线程上同步触发 WMI 查询（耗时 200–800ms）以及逐像素同步写盘 JSON。
- **解决**：
  - 所有 WMI / EC 轮询移至 `Task.Run` 后台线程，并防止重入重叠。
  - 拖动滑块仅即时更新目标占空比（volatile 内存写入），不触发轮询。
  - 配置文件写入增加 **`400ms` 防抖定时器**。

---

## 8. 打包与运行注意事项

- **自包含 vs 精简版**：`--self-contained true` 会把约 150 MB 的 `.NET 11` 运行时打包进去（安装包约 53 MB）；本项目默认使用 `--self-contained false`（安装包约 **2.15 MB**），目标电脑需安装 `.NET 11 Desktop Runtime`。
- **单实例控制**：GUI 启动使用 `Global\McrFanControl_SingleInstance` 互斥体 + `EventWaitHandle` 唤醒已有窗口（`--self-test` 等 CLI 参数不受限制）。
- **开机自启**：因程序需要管理员权限（`requireAdministrator`），改用 Windows **计划任务**（`ONLOGON` + `RL HIGHEST`），避免开机弹 UAC。

---

## 9. EC 固件进入“主动抢占”状态导致手动调速周期性一抽一抽

- **现象**：固定转速模式刚开始正常，约 30–90 秒后双风扇周期性从目标转速掉到 100–400 RPM 又恢复（转一下停一下），高档（89%/100%）和低档都会出现，重启程序无效。
- **实测排查**：
  - 仅用 WMI `0x0D` 只读观察 RPM 即可复现，与观察工具无关。
  - 故障期间保活线程 30ms 写入全部成功、无卡顿、无互斥锁超时，`DCR` 回读一直是目标值，但转速掉到接近 0 ——说明 EC 固件在两次写入之间以更高频率把 `DCR2/DCR3` 覆盖回它自己的目标值。
  - 触发：长时间低占空比导致风扇失速（实测 10% 时 RPM 归零）后，EC 进入风扇保护/主动控制状态并**跨程序重启保留**。
  - 恢复：停止手动保活让 EC 自动温控运行约 60 秒，并切换一次 WMI `0x08` 风扇模式（静音/均衡/狂暴），EC 即退出抢占，之后 30ms 保活 100 秒完全稳定。
- **解决**：
  - 非零目标占空比强制下限 **25%**（`IteEcService.MinSpinPercent`，`ApplyDutyFloor`；0% 仍表示停转），避免低占空比堵转触发 EC 保护。
  - 保活线程每 ~120ms 做“写入 → 回读校验”，连续 4 次发现被 EC 覆盖则判定抢占；`MainWindow` 自动暂停保活、切换 WMI 模式复位 EC，3 秒后重新接管；若 60 秒内复发则改为交还 EC 自动运行 60 秒再接管，并写入日志提示。
  - 顺带修复 `Global\Access_EC` 互斥锁只在 `WaitOne` 后直接 `Dispose` 而不 `ReleaseMutex` 的问题（遗留为 abandoned 会导致后续 `WaitOne` 全部超时、I2EC 访问失去保护）。

---
