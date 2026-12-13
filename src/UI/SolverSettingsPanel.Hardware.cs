using Godot;

namespace CombatSolver;

internal sealed partial class SolverSettingsPanel
{
    private OptionButton _hardwareMode = null!;
    private Button _testHardware = null!;
    private Label _hardwareSummary = null!;
    private Task<PressureBenchmark>? _hardwareTest;

    private void AddHardwareControls(VBoxContainer content)
    {
        var grid = CreateSettingsGrid();
        _hardwareMode = CreateOptionInput(260);
        _hardwareMode.AddItem(SolverText.Get("自动（按实测耗时）"), (int)HardwareMode.Auto);
        _hardwareMode.AddItem(SolverText.Get("强制 GPU"), (int)HardwareMode.ForceGpu);
        _hardwareMode.AddItem(SolverText.Get("仅 CPU SIMD"), (int)HardwareMode.CpuSimd);
        _hardwareMode.ItemSelected += index =>
        {
            if (!_loading)
                SolverSettings.Update(SolverSettings.Current with
                { HardwareAcceleration = (HardwareMode)_hardwareMode.GetItemId((int)index) });
        };
        AddBasicRow(grid, SolverText.Get("候选评分引擎"), _hardwareMode);
        _testHardware = SolverUiTokens.CreateButton(SolverText.Get("测试加速 / 自检跑分"), SolverButtonStyle.Secondary);
        _testHardware.Pressed += () =>
        {
            _hardwareTest = HardwareAcceleration.TestAsync();
            RefreshHardware();
        };
        AddBasicRow(grid, SolverText.Get("设备测试"), _testHardware);
        AddSettingsSection(content, SolverText.Get("硬件加速"),
            SolverText.Get("GPU 计时包含排队、传输和读回。压力和价值从 512 项起测，动作和选牌从 1024 项起测，另测 2048 项。自动模式只在达到起测规模且显卡更快时派发。强制 GPU 仍保留超时回退。"), grid);
        _hardwareSummary = SolverUiTokens.CreateLabel("", SolverUiTokens.Type.Caption, SolverUiTokens.Palette.TextPrimary);
        _hardwareSummary.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        content.AddChild(_hardwareSummary);
        var refresh = new Godot.Timer { WaitTime = 0.75, Autostart = true };
        refresh.Timeout += () => { if (_hardwareSummary.IsVisibleInTree()) RefreshHardware(); };
        content.AddChild(refresh);
    }

    private void RefreshHardware()
    {
        bool testing = _hardwareTest is { IsCompleted: false };
        _testHardware.Disabled = testing;
        _hardwareSummary.Text = FormatHardware(testing, HardwareAcceleration.LastTest, _hardwareTest?.Exception);
    }

    private static string FormatHardware(bool testing, PressureBenchmark? benchmark, Exception? error)
    {
        var workers = WorkerActivity.Latest;
        string status = HardwareAcceleration.Status switch
        {
            "Created" => SolverText.Get("待自检"),
            "Initializing" => SolverText.Get("正在自检…"),
            "Ready" => SolverText.Get("对拍通过"),
            "Failed" => SolverText.Get("自检失败，使用 CPU"),
            _ => SolverText.Get("无计算设备，使用 CPU"),
        };
        string name = HardwareAcceleration.Adapter;
        if (name.Length == 0) name = "—";
        var lines = new List<string>
        {
            SolverText.Format($"显卡 {name} · {status}"),
            SolverText.Format($"价值网络批次 · GPU {HardwareAcceleration.ValueGpuBatches} / CPU {CombatValueNetwork.CpuBatches} · 合批派发 {HardwareAcceleration.MergedDispatches} 次"),
            SolverText.Format($"动作网络批次 · GPU {HardwareAcceleration.PolicyGpuBatches} / CPU {CombatPolicyNetwork.CpuBatches}"),
            SolverText.Format($"选牌网络批次 · GPU {HardwareAcceleration.ChoiceGpuBatches} / CPU {CombatChoiceNetwork.CpuBatches}"),
            SolverText.Format($"生存评分批次 · GPU {HardwareAcceleration.GpuBatches} / CPU {HardwareAcceleration.CpuBatches}"),
        };
        if (testing) lines.Add(SolverText.Get("正在对拍和计时…"));
        if (benchmark is { } test)
        {
            AddTimings(lines, SolverText.Get("价值网络 96→96→48→2"), test.ValueSmall, test.ValueLarge);
            AddTimings(lines, SolverText.Get("动作网络 96→64→32→1"), test.PolicySmall, test.PolicyLarge);
            AddTimings(lines, SolverText.Get("选牌网络 48→48→24→1"), test.ChoiceSmall, test.ChoiceLarge);
            AddTimings(lines, SolverText.Get("生存评分"), test.Small, test.Large);
        }
        if (error != null)
            lines.Add(error.GetBaseException().Message);
        else if (HardwareAcceleration.Failure is { } detail)
            lines.Add(detail);
        AddLanes(lines, SolverText.Get("单人"), WorkerActivity.LatestFor(team: false));
        AddLanes(lines, SolverText.Get("多人"), WorkerActivity.LatestFor(team: true));
        lines.AddRange([
            SolverText.Format($"CPU 搜索槽 {SearchWorkScheduler.ActiveLanes}/{SolverSettings.SearchThreadLimit} · 请求 #{workers.Id}"),
            SolverText.Format($"Worker 请求 {workers.Requested} → 准入 {workers.Admitted} → 启动 {workers.ProcessStarted}"),
            SolverText.Format($"热池复用 {workers.WarmReused} 次 · 最长派发耗时 {workers.WarmDispatchMs:F2} ms"),
            SolverText.Format($"恢复根 {workers.RootRestored} → 搜索 {workers.SearchStarted} → 完成 {workers.Completed}"),
            SolverText.Format($"Worker 转移 {workers.Transitions} · 贡献改进 {workers.Improvements} · 已核验候选 {workers.Verified}"),
        ]);
        if (workers.Children.Length != 0)
        {
            var slowest = workers.Children.MaxBy(x => Math.Max(Math.Max(x.CompletedMs, x.SearchStartedMs),
                Math.Max(x.RootRestoredMs, Math.Max(x.ProcessStartedMs, x.AdmittedMs))))!;
            lines.Add(SolverText.Format($"Worker 累计毫秒 · 准入 {slowest.AdmittedMs:F0} / 启动 {slowest.ProcessStartedMs:F0} / 恢复 {slowest.RootRestoredMs:F0} / 搜索 {slowest.SearchStartedMs:F0} / 完成 {slowest.CompletedMs:F0}"));
        }
        return string.Join("\n", lines);
    }

    private static void AddTimings(List<string> lines, string label, PressureTimings small, PressureTimings large)
    {
        foreach (var result in new[] { small, large })
        {
            string gpu = result.GpuMs is double ms ? SolverText.Format($"{ms:0.000} 毫秒") : "—";
            lines.Add(SolverText.Format($"{label} · {result.Count} 个候选 · CPU SIMD {result.CpuMs:0.000} 毫秒 / GPU {gpu}"));
        }
    }

    private static void AddLanes(List<string> lines, string kind, WorkerSnapshot? snapshot)
    {
        if (snapshot is not { } s)
        {
            lines.Add(SolverText.Format($"{kind} · 暂无搜索记录"));
            return;
        }
        lines.Add(SolverText.Format($"{kind} #{s.Id} · 进程内 {s.LaneCount} 路 · 启动 {s.StartupMs:F2} ms · 辅路改进 {s.LaneImprovements} 次"));
        string counts = s.LaneCount == 0 ? "—" : string.Join(" / ", s.PerLane.Take(s.LaneCount));
        lines.Add(SolverText.Format($"共转移 {s.LaneTransitions} 次 · 各路转移 {counts} · 核验 {s.Verified} 个候选"));
    }
}
