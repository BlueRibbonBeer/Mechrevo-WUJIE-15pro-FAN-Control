using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using McrFanControl.Models;
using McrFanControl.Services;

namespace McrFanControl;

public partial class MainWindow : Window
{
    private readonly ConfigService _configService = new();
    private readonly MifsWmiService _wmi = new();
    private readonly IteEcService _iteEc = new();
    private readonly AmdTctlService _amdTctl = new();
    private readonly SensorService _sensors = new();
    private readonly FanCurveEngine _curveEngine = new();
    private readonly ThemeService _themeService = new();
    private readonly TrayService _trayService = new();
    private readonly DispatcherTimer _timer = new();
    private readonly DispatcherTimer _saveTimer = new();

    private FanConfig _config;
    private bool _uiReady;
    private bool _syncingSliders;
    private bool _forceExit;
    private bool _shownTrayBalloon;
    private int _isPolling;
    private byte _lastAppliedPerfMode = 0xFF;
    private MoreWindow? _moreWindow;
    private bool _recovering;
    private DateTime _lastRecoveryUtc = DateTime.MinValue;

    public MainWindow()
    {
        InitializeComponent();

        _config = _configService.Load();

        // Apply Light / Dark / Follow System immediately
        _themeService.ThemeChanged += _ => Dispatcher.BeginInvoke(RefreshCurveEditorBinding);
        _themeService.Apply(_config.ThemeMode);

        // Setup tray callbacks
        _trayService.ShowRequested += () => Dispatcher.BeginInvoke(RestoreFromTray);
        _trayService.AutoEcRequested += () => Dispatcher.BeginInvoke(() => BtnRestoreAuto_Click(this, new RoutedEventArgs()));
        _trayService.ExitRequested += () => Dispatcher.BeginInvoke(ExitApplication);

        _wmi.LogMessage += msg => Dispatcher.BeginInvoke(() => AppendLog(msg));

        TxtMachineInfo.Text = $"{_sensors.MachineModel}  |  主板: {_sensors.BaseBoard}  |  BIOS: {_sensors.BiosVersion}  |  {_sensors.CpuName}";

        bool wmiConnected = _wmi.Connect();
        bool ecConnected = _iteEc.Open();
        bool tctlConnected = _amdTctl.Open();
        if (tctlConnected)
        {
            AppendLog($"[{DateTime.Now:HH:mm:ss}] 已启用 AMD Ryzen Tctl 温度读取 (SMN 0x00059800)");
        }
        if (ecConnected)
        {
            TxtWmiBadge.Text = $"IT5570 PWM 直控 (0..{_iteEc.PwmMax})";
            AppendLog($"[{DateTime.Now:HH:mm:ss}] 已启用 PawnIO ITE IT{_iteEc.ChipId:X4} 直控: DCR2(0x1804)=风扇1, DCR3(0x1805)=风扇2, CTR0={_iteEc.PwmMax}");
        }
        else if (wmiConnected)
        {
            TxtWmiBadge.Text = $"WMI 3档模式 ({_wmi.InstanceName})";
            AppendLog($"[{DateTime.Now:HH:mm:ss}] 提示: ITE EC 直控未就绪 ({_iteEc.LastError})，已回退到 WMI 3档模式");
        }
        else
        {
            TxtWmiBadge.Text = "未连接硬件";
            AppendLog($"[{DateTime.Now:HH:mm:ss}] 警告: {_wmi.LastError}");
        }

        LoadConfigToUi();
        _uiReady = true;

        CurveEditor.CurveChanged += OnCurveChanged;

        // Debounced config writer (avoids synchronous disk I/O on every slider drag tick)
        _saveTimer.Interval = TimeSpan.FromMilliseconds(400);
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            _configService.Save(_config);
        };

        _timer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(_config.PollIntervalMs, 500, 10000));
        _timer.Tick += Timer_Tick;
        _timer.Start();

        PollOnce();
    }

    private void LoadConfigToUi()
    {
        switch (_config.ThemeMode)
        {
            case AppThemeMode.System: RbThemeSystem.IsChecked = true; break;
            case AppThemeMode.Light: RbThemeLight.IsChecked = true; break;
            case AppThemeMode.Dark: RbThemeDark.IsChecked = true; break;
        }

        ChkSafeReadOnly.IsChecked = _config.SafeReadOnlyMode;
        ChkLinkFans.IsChecked = _config.LinkFans;
        ChkManualLinkFans.IsChecked = _config.LinkFans;
        RbEditFan2.IsEnabled = !_config.LinkFans;
        if (_config.LinkFans) RbEditFan1.IsChecked = true;

        _syncingSliders = true;
        SliderManualFan1.Value = Math.Clamp(_config.ManualFan1Percent, 0, 100);
        SliderManualFan2.Value = Math.Clamp(_config.ManualFan2Percent, 0, 100);
        TxtManualFan1Val.Text = $"{_config.ManualFan1Percent}%";
        TxtManualFan2Val.Text = $"{_config.ManualFan2Percent}%";
        _syncingSliders = false;

        var s = _config.Strategy;
        ChkStopBelowStart.IsChecked = s.StopBelowStartTemp;
        SliderStartTemp.Value = s.StartTempC;
        SliderHysteresis.Value = s.HysteresisC;
        SliderSpinUp.Value = s.SpinUpDelaySeconds;
        SliderSpinDown.Value = s.SpinDownDelaySeconds;
        SliderSafetyTemp.Value = s.SafetyTempC;
        ChkSafetyForceMax.IsChecked = s.SafetyForceMax;
        ChkMinimizeToTray.IsChecked = _config.MinimizeToTray;
        ChkRestoreOnExit.IsChecked = _config.RestoreAutoOnExit;
        UpdateStrategyLabels();

        switch (_config.Mode)
        {
            case FanControlMode.AutoEc: RbAutoEc.IsChecked = true; break;
            case FanControlMode.Quiet: RbQuiet.IsChecked = true; break;
            case FanControlMode.Balanced: RbBalanced.IsChecked = true; break;
            case FanControlMode.Performance: RbPerformance.IsChecked = true; break;
            case FanControlMode.CustomCurve: RbCustomCurve.IsChecked = true; break;
            case FanControlMode.ManualFixed: RbManualFixed.IsChecked = true; break;
        }

        PanelManualSlider.Visibility = _config.Mode == FanControlMode.ManualFixed ? Visibility.Visible : Visibility.Collapsed;
        RefreshCurveEditorBinding();
    }

    private void RefreshCurveEditorBinding()
    {
        bool editFan2 = RbEditFan2.IsChecked == true && !_config.LinkFans;
        CurveEditor.CurvePoints = editFan2 ? _config.Fan2Curve : _config.Fan1Curve;

        var colorKey = editFan2 ? "CurveFan2Color" : "CurveFan1Color";
        var fallback = editFan2 ? Color.FromRgb(245, 158, 11) : Color.FromRgb(20, 184, 166);
        CurveEditor.AccentColor = Application.Current?.TryFindResource(colorKey) is Color c ? c : fallback;

        CurveEditor.StartTemp = _config.Strategy.StartTempC;
        CurveEditor.SafetyTemp = _config.Strategy.SafetyTempC;
        CurveEditor.ShowStartTemp = _config.Strategy.StopBelowStartTemp;
        CurveEditor.InvalidateVisual();
    }

    private void UpdateStrategyLabels()
    {
        TxtStartTempVal.Text = $"{SliderStartTemp.Value:F0}°C";
        TxtHysteresisVal.Text = $"{SliderHysteresis.Value:F0}°C";
        TxtSpinUpVal.Text = $"{SliderSpinUp.Value:F0}s";
        TxtSpinDownVal.Text = $"{SliderSpinDown.Value:F0}s";
        TxtSafetyTempVal.Text = $"{SliderSafetyTemp.Value:F0}°C";
    }

    private void ScheduleSave()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void Timer_Tick(object? sender, EventArgs e) => PollOnce();

    private async void PollOnce()
    {
        // Prevent overlapping background polls and keep UI thread 100% free
        if (Interlocked.Exchange(ref _isPolling, 1) == 1)
            return;

        try
        {
            var result = await Task.Run(() =>
            {
                var snap = _sensors.ReadSnapshot();
                var ecRpm = _iteEc.IsReady ? _iteEc.ReadFanRpm() : (Valid: false, Fan1Rpm: 0, Fan2Rpm: 0);
                var tctl = _amdTctl.IsReady ? _amdTctl.ReadTctlC() : (Valid: false, TempC: 0.0, Raw: 0u);
                if (tctl.Valid)
                {
                    snap = snap with { CpuTempC = tctl.TempC, TempValid = true, TempSource = "AMD Tctl" };
                }
                else
                {
                    var ecTemp = _iteEc.IsReady ? _iteEc.ReadCpuTempC() : (Valid: false, TempC: 0.0, Source: "");
                    if (ecTemp.Valid)
                    {
                        snap = snap with { CpuTempC = ecTemp.TempC, TempValid = true, TempSource = ecTemp.Source };
                    }
                }

                bool rpmValid = ecRpm.Valid;
                int f1Rpm = ecRpm.Fan1Rpm;
                int f2Rpm = ecRpm.Fan2Rpm;

                if (!rpmValid)
                {
                    var wmiRpm = _wmi.ReadFanRpm();
                    rpmValid = wmiRpm.Valid;
                    f1Rpm = wmiRpm.Fan1Rpm;
                    f2Rpm = wmiRpm.Fan2Rpm;
                }

                return (snap, rpmValid, f1Rpm, f2Rpm);
            });

            if (_forceExit) return;

            var (snap, rpmValid, f1Rpm, f2Rpm) = result;

            if (snap.TempValid)
            {
                TxtTemp.Text = $"{snap.CpuTempC:F1}";
                TxtTempSource.Text = snap.TempSource;
                CurveEditor.CurrentTemp = snap.CpuTempC;
            }
            else
            {
                TxtTemp.Text = "--";
                TxtTempSource.Text = snap.TempSource;
            }

            TxtCpuLoad.Text = $"{snap.CpuLoadPercent:F0}";

            if (rpmValid)
            {
                TxtFan1Rpm.Text = f1Rpm.ToString();
                TxtFan2Rpm.Text = f2Rpm.ToString();
                _trayService.UpdateTooltip($"MCR {snap.CpuTempC:F0}°C | F1:{f1Rpm} F2:{f2Rpm} RPM");
            }
            else
            {
                TxtFan1Rpm.Text = "--";
                TxtFan2Rpm.Text = "--";
                _trayService.UpdateTooltip($"MCR Fan Control | {snap.CpuTempC:F0}°C");
            }

            // Tray icon spins with the real fan speed (static when fans are stopped / unreadable)
            _trayService.SetSpinSpeed(rpmValid ? Math.Max(f1Rpm, f2Rpm) : 0);

            ApplyControlStrategy(snap);
        }
        finally
        {
            Interlocked.Exchange(ref _isPolling, 0);
        }
    }

    private void ApplyControlStrategy(SystemSnapshot snap)
    {
        if (_config.Mode == FanControlMode.AutoEc)
        {
            StopPwmHold();
            TxtTargetDuty.Text = "EC";
            TxtTargetDutyUnit.Text = "";
            TxtDecisionReason.Text = "系统 EC 自动温控";
            CurveEditor.CurrentDuty = snap.TempValid ? FanCurveEngine.EvaluateCurve(_config.Fan1Curve, snap.CpuTempC) : 0;
            return;
        }

        if (_config.Mode is FanControlMode.Quiet or FanControlMode.Balanced or FanControlMode.Performance)
        {
            StopPwmHold();
            var (label, hwMode) = _config.Mode switch
            {
                FanControlMode.Quiet => ("静音", MifsWmiService.PerfModeQuiet),
                FanControlMode.Balanced => ("均衡", MifsWmiService.PerfModeBalanced),
                FanControlMode.Performance => ("狂暴", MifsWmiService.PerfModePerformance),
                _ => ("均衡", MifsWmiService.PerfModeBalanced)
            };
            TxtTargetDuty.Text = label;
            TxtTargetDutyUnit.Text = "";
            TxtDecisionReason.Text = _config.SafeReadOnlyMode
                ? "仅监控模式(未下发)"
                : $"WMI 0x08 = {hwMode}";
            CurveEditor.CurrentDuty = snap.TempValid ? FanCurveEngine.EvaluateCurve(_config.Fan1Curve, snap.CpuTempC) : 0;
            return;
        }

        if (_config.Mode == FanControlMode.ManualFixed)
        {
            int f1 = IteEcService.ApplyDutyFloor(_config.ManualFan1Percent);
            int f2 = IteEcService.ApplyDutyFloor(_config.ManualFan2Percent);
            TxtTargetDuty.Text = f1 == f2 ? $"{f1}" : $"{f1}/{f2}";
            TxtTargetDutyUnit.Text = " %";
            CurveEditor.CurrentDuty = RbEditFan2.IsChecked == true && !_config.LinkFans ? f2 : f1;

            if (_iteEc.IsReady)
            {
                TxtDecisionReason.Text = _recovering
                    ? "EC 抢占恢复中，暂时交还 EC 自动温控..."
                    : _config.SafeReadOnlyMode
                        ? $"[模拟] IT5570 F1:{f1}% F2:{f2}%"
                        : $"IT5570 直控 F1:{f1}% / F2:{f2}%";

                if (!_config.SafeReadOnlyMode)
                {
                    StartOrUpdatePwmHold(f1, f2);
                    MaybeRecoverFromEcFighting();
                }
                else
                    StopPwmHold();
            }
            else
            {
                StopPwmHold();
                int avg = (f1 + f2) / 2;
                var (tierMode, tierName) = DutyToHardwareTier(avg);
                TxtDecisionReason.Text = _config.SafeReadOnlyMode
                    ? $"[模拟] 档位:{tierName}"
                    : $"WMI仅支持3档 → {tierName}({tierMode})";
                if (!_config.SafeReadOnlyMode)
                    ApplyHardwareTier(tierMode, $"手动滑块均值 {avg}%");
            }
            return;
        }

        if (_config.Mode == FanControlMode.CustomCurve)
        {
            if (!snap.TempValid)
            {
                StopPwmHold();
                TxtTargetDuty.Text = "EC";
                TxtTargetDutyUnit.Text = "";
                TxtDecisionReason.Text = "温度无效，保持安全回退";
                return;
            }

            var decision = _curveEngine.Evaluate(snap.CpuTempC, _config);
            int d1 = IteEcService.ApplyDutyFloor(decision.Fan1TargetPercent);
            int d2 = IteEcService.ApplyDutyFloor(decision.Fan2TargetPercent);
            CurveEditor.CurrentDuty = RbEditFan2.IsChecked == true && !_config.LinkFans ? d2 : d1;

            if (_iteEc.IsReady)
            {
                TxtTargetDuty.Text = d1 == d2 ? $"{d1}" : $"{d1}/{d2}";
                TxtTargetDutyUnit.Text = " %";
                TxtDecisionReason.Text = _recovering
                    ? "EC 抢占恢复中，暂时交还 EC 自动温控..."
                    : _config.SafeReadOnlyMode
                        ? $"[模拟] {decision.Reason}"
                        : decision.Reason;

                if (_config.SafeReadOnlyMode || (decision.SafetyOverrideActive && !_config.Strategy.SafetyForceMax))
                    StopPwmHold();
                else
                {
                    StartOrUpdatePwmHold(d1, d2);
                    MaybeRecoverFromEcFighting();
                }
            }
            else
            {
                StopPwmHold();
                int peakTarget = Math.Max(d1, d2);
                var (tierMode, tierName) = decision.SafetyOverrideActive
                    ? (MifsWmiService.PerfModePerformance, "狂暴")
                    : DutyToHardwareTier(peakTarget);

                TxtTargetDuty.Text = tierName;
                TxtTargetDutyUnit.Text = $" ({peakTarget}%)";
                TxtDecisionReason.Text = _config.SafeReadOnlyMode
                    ? $"[模拟] {decision.Reason}"
                    : $"{decision.Reason} → 0x08={tierMode}";

                if (!_config.SafeReadOnlyMode)
                    ApplyHardwareTier(tierMode, $"曲线目标 {peakTarget}%");
            }
        }
    }

    private void StartOrUpdatePwmHold(int fan1Percent, int fan2Percent)
    {
        if (_recovering) return;
        _iteEc.StartHold(fan1Percent, fan2Percent, intervalMs: 30);
    }

    private void StopPwmHold()
    {
        _iteEc.StopHold();
    }

    /// <summary>
    /// Detects the EC firmware continuously overwriting our PWM duty (fans audibly pulsing)
    /// and resets the EC fan control state by releasing control and cycling the WMI fan mode.
    /// </summary>
    private async void MaybeRecoverFromEcFighting()
    {
        if (_recovering || !_iteEc.IsEcFighting) return;

        _recovering = true;
        bool repeated = (DateTime.UtcNow - _lastRecoveryUtc).TotalSeconds < 60;
        _lastRecoveryUtc = DateTime.UtcNow;
        // A quick retry first; if the takeover recurs right away, let the EC run on its own
        // for a full minute before taking over again.
        int waitMs = repeated ? 60_000 : 3_000;

        try
        {
            AppendLog($"[{DateTime.Now:HH:mm:ss}] 检测到 EC 固件抢占 PWM（风扇一抽一抽），暂停手动保活并复位 EC 风扇模式...");
            StopPwmHold();
            _iteEc.ClearFightState();
            _wmi.SetPerformanceMode(MifsWmiService.PerfModeBalanced);
            _lastAppliedPerfMode = MifsWmiService.PerfModeBalanced;

            int waited = 0;
            while (waited < waitMs && !_forceExit)
            {
                await Task.Delay(500);
                waited += 500;
            }
            if (!_forceExit)
            {
                _iteEc.ClearFightState();
                AppendLog($"[{DateTime.Now:HH:mm:ss}] EC 抢占恢复完成（交还 EC 自动 {(waitMs / 1000)}s），重新应用当前模式");
            }
        }
        finally
        {
            _recovering = false;
        }

        if (!_forceExit)
            PollOnce();
    }

    private static (byte Mode, string Name) DutyToHardwareTier(int dutyPercent)
    {
        if (dutyPercent <= 30) return (MifsWmiService.PerfModeQuiet, "静音");
        if (dutyPercent <= 65) return (MifsWmiService.PerfModeBalanced, "均衡");
        return (MifsWmiService.PerfModePerformance, "狂暴");
    }

    private void ApplyHardwareTier(byte mode, string reason)
    {
        if (mode == _lastAppliedPerfMode)
            return;

        var res = _wmi.SetPerformanceMode(mode);
        if (res.Success)
        {
            _lastAppliedPerfMode = mode;
            AppendLog($"[{DateTime.Now:HH:mm:ss}] 策略联动切换 0x08={mode} ({reason})");
        }
    }

    private void ThemeMode_Checked(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        AppThemeMode mode = AppThemeMode.System;
        if (RbThemeLight.IsChecked == true) mode = AppThemeMode.Light;
        else if (RbThemeDark.IsChecked == true) mode = AppThemeMode.Dark;

        _config.ThemeMode = mode;
        _themeService.Apply(mode);
        _configService.Save(_config);
    }

    private void Mode_Checked(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;

        FanControlMode newMode = FanControlMode.AutoEc;
        if (RbAutoEc.IsChecked == true) newMode = FanControlMode.AutoEc;
        else if (RbQuiet.IsChecked == true) newMode = FanControlMode.Quiet;
        else if (RbBalanced.IsChecked == true) newMode = FanControlMode.Balanced;
        else if (RbPerformance.IsChecked == true) newMode = FanControlMode.Performance;
        else if (RbCustomCurve.IsChecked == true) newMode = FanControlMode.CustomCurve;
        else if (RbManualFixed.IsChecked == true) newMode = FanControlMode.ManualFixed;

        _config.Mode = newMode;
        PanelManualSlider.Visibility = newMode == FanControlMode.ManualFixed ? Visibility.Visible : Visibility.Collapsed;
        _curveEngine.Reset();

        if (!_config.SafeReadOnlyMode)
        {
            switch (newMode)
            {
                case FanControlMode.AutoEc:
                    StopPwmHold();
                    _wmi.SetPerformanceMode(MifsWmiService.PerfModeBalanced);
                    _lastAppliedPerfMode = MifsWmiService.PerfModeBalanced;
                    break;
                case FanControlMode.Quiet:
                    StopPwmHold();
                    _wmi.SetPerformanceMode(MifsWmiService.PerfModeQuiet);
                    _lastAppliedPerfMode = MifsWmiService.PerfModeQuiet;
                    break;
                case FanControlMode.Balanced:
                    StopPwmHold();
                    _wmi.SetPerformanceMode(MifsWmiService.PerfModeBalanced);
                    _lastAppliedPerfMode = MifsWmiService.PerfModeBalanced;
                    break;
                case FanControlMode.Performance:
                    StopPwmHold();
                    _wmi.SetPerformanceMode(MifsWmiService.PerfModePerformance);
                    _lastAppliedPerfMode = MifsWmiService.PerfModePerformance;
                    break;
                case FanControlMode.ManualFixed:
                    if (_iteEc.IsReady)
                        AppendLog($"[{DateTime.Now:HH:mm:ss}] 已进入 ITE IT5570 双风扇独立 1% PWM 直控模式 (15ms 后台保活)");
                    else
                        AppendLog($"[{DateTime.Now:HH:mm:ss}] 提示: IT5570 直控未启用，当前回退至 0x08 三档映射");
                    break;
                case FanControlMode.CustomCurve:
                    if (_iteEc.IsReady)
                        AppendLog($"[{DateTime.Now:HH:mm:ss}] 已进入 ITE IT5570 自定义边界曲线模式 (15ms 后台保活)");
                    break;
            }
        }

        _configService.Save(_config);
        AppendLog($"[{DateTime.Now:HH:mm:ss}] 切换模式 -> {newMode}");
        PollOnce();
    }

    private void SliderManualFan1_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_uiReady || _syncingSliders) return;
        int val = (int)Math.Round(SliderManualFan1.Value);
        _config.ManualFan1Percent = val;
        TxtManualFan1Val.Text = $"{val}%";

        if (_config.LinkFans)
        {
            _syncingSliders = true;
            _config.ManualFan2Percent = val;
            SliderManualFan2.Value = val;
            TxtManualFan2Val.Text = $"{val}%";
            _syncingSliders = false;
        }

        ApplyManualTargetInstant();
        ScheduleSave();
    }

    private void SliderManualFan2_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_uiReady || _syncingSliders) return;
        int val = (int)Math.Round(SliderManualFan2.Value);
        _config.ManualFan2Percent = val;
        TxtManualFan2Val.Text = $"{val}%";

        if (_config.LinkFans)
        {
            _syncingSliders = true;
            _config.ManualFan1Percent = val;
            SliderManualFan1.Value = val;
            TxtManualFan1Val.Text = $"{val}%";
            _syncingSliders = false;
        }

        ApplyManualTargetInstant();
        ScheduleSave();
    }

    private void ApplyManualTargetInstant()
    {
        if (_config.Mode != FanControlMode.ManualFixed) return;
        int f1 = IteEcService.ApplyDutyFloor(_config.ManualFan1Percent);
        int f2 = IteEcService.ApplyDutyFloor(_config.ManualFan2Percent);
        TxtTargetDuty.Text = f1 == f2 ? $"{f1}" : $"{f1}/{f2}";
        TxtTargetDutyUnit.Text = " %";
        CurveEditor.CurrentDuty = RbEditFan2.IsChecked == true && !_config.LinkFans ? f2 : f1;

        if (_iteEc.IsReady)
        {
            TxtDecisionReason.Text = _config.SafeReadOnlyMode
                ? $"[模拟] IT5570 F1:{f1}% F2:{f2}%"
                : $"IT5570 直控 F1:{f1}% / F2:{f2}%";
            if (!_config.SafeReadOnlyMode)
            {
                StartOrUpdatePwmHold(f1, f2);
                MaybeRecoverFromEcFighting();
            }
        }
    }

    private void OnCurveChanged()
    {
        if (!_uiReady) return;
        if (_config.LinkFans)
            _config.Fan2Curve = _config.Fan1Curve.Select(p => p.Clone()).ToList();
        ScheduleSave();
    }

    private void ChkLinkFans_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        bool link = (sender as System.Windows.Controls.CheckBox)?.IsChecked == true;
        _config.LinkFans = link;

        _uiReady = false;
        ChkLinkFans.IsChecked = link;
        ChkManualLinkFans.IsChecked = link;
        _uiReady = true;

        RbEditFan2.IsEnabled = !link;
        if (link)
        {
            RbEditFan1.IsChecked = true;
            _config.Fan2Curve = _config.Fan1Curve.Select(p => p.Clone()).ToList();

            _syncingSliders = true;
            _config.ManualFan2Percent = _config.ManualFan1Percent;
            SliderManualFan2.Value = _config.ManualFan1Percent;
            TxtManualFan2Val.Text = $"{_config.ManualFan1Percent}%";
            _syncingSliders = false;
        }
        RefreshCurveEditorBinding();
        _configService.Save(_config);
        if (_config.Mode == FanControlMode.ManualFixed)
            PollOnce();
    }

    private void EditFan_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        RefreshCurveEditorBinding();
    }

    private void BtnPresetQuiet_Click(object sender, RoutedEventArgs e) => ApplyCurvePreset(FanConfig.CreateDefaultQuietCurve(), "静音预设");
    private void BtnPresetBalanced_Click(object sender, RoutedEventArgs e) => ApplyCurvePreset(FanConfig.CreateDefaultBalancedCurve(), "均衡预设");
    private void BtnPresetAggressive_Click(object sender, RoutedEventArgs e) => ApplyCurvePreset(FanConfig.CreateDefaultAggressiveCurve(), "激进预设");

    private void ApplyCurvePreset(List<CurvePoint> preset, string name)
    {
        if (_config.LinkFans || RbEditFan1.IsChecked == true)
            _config.Fan1Curve = preset.Select(p => p.Clone()).ToList();
        if (_config.LinkFans || RbEditFan2.IsChecked == true)
            _config.Fan2Curve = preset.Select(p => p.Clone()).ToList();

        RefreshCurveEditorBinding();
        _configService.Save(_config);
        AppendLog($"[{DateTime.Now:HH:mm:ss}] 已加载曲线: {name}");
    }

    private void StrategySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_uiReady) return;
        UpdateStrategyLabels();
        SyncStrategyFromUi();
    }

    private void Strategy_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        SyncStrategyFromUi();
    }

    private void SyncStrategyFromUi()
    {
        var s = _config.Strategy;
        s.StopBelowStartTemp = ChkStopBelowStart.IsChecked == true;
        s.StartTempC = SliderStartTemp.Value;
        s.HysteresisC = SliderHysteresis.Value;
        s.SpinUpDelaySeconds = SliderSpinUp.Value;
        s.SpinDownDelaySeconds = SliderSpinDown.Value;
        s.SafetyTempC = SliderSafetyTemp.Value;
        s.SafetyForceMax = ChkSafetyForceMax.IsChecked == true;
        _config.MinimizeToTray = ChkMinimizeToTray.IsChecked == true;
        _config.RestoreAutoOnExit = ChkRestoreOnExit.IsChecked == true;

        CurveEditor.StartTemp = s.StartTempC;
        CurveEditor.SafetyTemp = s.SafetyTempC;
        CurveEditor.ShowStartTemp = s.StopBelowStartTemp;
        CurveEditor.InvalidateVisual();

        ScheduleSave();
    }

    private void ChkSafeReadOnly_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        _config.SafeReadOnlyMode = ChkSafeReadOnly.IsChecked == true;
        _configService.Save(_config);
        AppendLog($"[{DateTime.Now:HH:mm:ss}] 仅监控(只读)模式: {(_config.SafeReadOnlyMode ? "开启" : "关闭")}");
    }

    private void BtnProbe_Click(object sender, RoutedEventArgs e)
    {
        foreach (var line in _wmi.RunReadOnlyProbe())
            AppendLog(line);
    }

    private void BtnRestoreAuto_Click(object sender, RoutedEventArgs e)
    {
        StopPwmHold();
        RbAutoEc.IsChecked = true;
        _wmi.SetPerformanceMode(MifsWmiService.PerfModeBalanced);
        _lastAppliedPerfMode = MifsWmiService.PerfModeBalanced;
    }

    // ----- "More" centered dialog -----

    private MoreWindow EnsureMoreWindow()
    {
        if (_moreWindow != null) return _moreWindow;

        _moreWindow = new MoreWindow();
        _moreWindow.SetAutoStartChecked(AutoStartService.IsEnabled());
        _moreWindow.ProbeRequested += () => BtnProbe_Click(this, new RoutedEventArgs());
        _moreWindow.AutoStartChanged += enable =>
        {
            var (ok, msg) = AutoStartService.SetEnabled(enable);
            AppendLog($"[{DateTime.Now:HH:mm:ss}] 开机自启: {msg}");
            if (!ok)
                _moreWindow?.SetAutoStartChecked(!enable);
        };
        _moreWindow.Hidden += () =>
        {
            if (BtnMore.IsChecked == true)
                BtnMore.IsChecked = false;
            BtnMore.Content = "更多 ▾";
        };
        return _moreWindow;
    }

    private void BtnMore_Changed(object sender, RoutedEventArgs e)
    {
        bool open = BtnMore.IsChecked == true;
        BtnMore.Content = open ? "更多 ▴" : "更多 ▾";
        if (open)
        {
            var win = EnsureMoreWindow();
            // Re-center on the main window every time it is opened
            if (win.IsVisible)
                win.Hide();
            win.ShowCentered(this);
        }
        else
        {
            _moreWindow?.Hide();
        }
    }

    private void AppendLog(string message)
    {
        EnsureMoreWindow().AppendLog(message);
    }

    // Custom title bar actions & tray management
    private void BtnMinimizeToTray_Click(object sender, RoutedEventArgs e) => HideToTray();
    private void BtnMinimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void BtnMaximize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_StateChanged(object sender, EventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            WindowShell.CornerRadius = new CornerRadius(0);
            WindowShell.BorderThickness = new Thickness(0);
            WindowShell.Margin = new Thickness(7);
            IconMax.Data = Geometry.Parse("M3,1.5 L10.5,1.5 L10.5,9 M1.5,3.5 L8.5,3.5 L8.5,10.5 L1.5,10.5 Z");
        }
        else
        {
            WindowShell.CornerRadius = new CornerRadius(10);
            WindowShell.BorderThickness = new Thickness(1);
            WindowShell.Margin = new Thickness(0);
            IconMax.Data = Geometry.Parse("M1.5,1.5 L10.5,1.5 L10.5,10.5 L1.5,10.5 Z");

            if (WindowState == WindowState.Minimized && _config.MinimizeToTray)
            {
                HideToTray();
            }
        }
    }

    private void HideToTray()
    {
        Hide();
        if (!_shownTrayBalloon)
        {
            _shownTrayBalloon = true;
            _trayService.ShowMinimizedBalloon();
        }
    }

    public void BringToFront() => RestoreFromTray();

    private void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    private void ExitApplication()
    {
        _forceExit = true;
        Close();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_forceExit && _config.MinimizeToTray)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        StopPwmHold();
        _saveTimer.Stop();
        _timer.Stop();
        if (_config.RestoreAutoOnExit && !_config.SafeReadOnlyMode)
        {
            _wmi.SetPerformanceMode(MifsWmiService.PerfModeBalanced);
        }
        _configService.Save(_config);
        _trayService.Dispose();
        _themeService.Dispose();
        _amdTctl.Dispose();
        _iteEc.Dispose();
        _wmi.Dispose();
    }
}
