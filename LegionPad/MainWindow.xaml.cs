using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LegionPad.Core;

namespace LegionPad;

public partial class MainWindow : Window
{
    private readonly Engine _engine;
    private readonly AppSettings _s;
    private readonly DispatcherTimer _statusTimer;
    private readonly ObservableCollection<MappingRow> _rows = new();
    private System.Windows.Forms.NotifyIcon? _tray;
    private bool _loading = true;
    private bool _exiting;

    private static readonly PadButton[] HoldButtons =
    [
        PadButton.LT, PadButton.RT, PadButton.LB, PadButton.RB,
        PadButton.Y1, PadButton.Y2, PadButton.Y3, PadButton.M1, PadButton.M2, PadButton.M3,
    ];

    public MainWindow(Engine engine)
    {
        InitializeComponent();
        _engine = engine;
        _s = engine.Settings;

        foreach (PadButton b in HoldButtons)
            CmbHoldButton.Items.Add(DefaultMapping.Label(b));

        LoadOptions();
        BuildMappingRows();
        _loading = false;

        CreateTray();

        _engine.ModeChanged += mode => Dispatcher.InvokeAsync(() => OnModeChanged(mode));

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _statusTimer.Tick += (_, _) => RefreshStatus();
        _statusTimer.Start();

        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized) HideToTray();
        };
    }

    // ------------------------------------------------------------------ tray

    private void CreateTray()
    {
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Open LegionPad", null, (_, _) => ShowFromTray());
        menu.Items.Add("Re-hide controller", null, (_, _) => _engine.RequestHide());
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApp());

        System.Drawing.Icon icon;
        try
        {
            icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? System.Drawing.SystemIcons.Application;
        }
        catch
        {
            icon = System.Drawing.SystemIcons.Application;
        }

        _tray = new System.Windows.Forms.NotifyIcon
        {
            Icon = icon,
            Text = "LegionPad",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _tray.DoubleClick += (_, _) => ShowFromTray();
    }

    public void StartInTray()
    {
        // create the window handle without showing it, so the tray works straight away
        _ = new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle();
        HideToTray();
    }

    private void HideToTray()
    {
        Hide();
        _statusTimer.Stop();
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        _statusTimer.Start();
    }

    private void ExitApp()
    {
        _exiting = true;
        _tray?.Dispose();
        _tray = null;
        Close();
        Application.Current.Shutdown();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting && _s.CloseToTray)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        if (!_exiting)
        {
            _exiting = true;
            _tray?.Dispose();
            _tray = null;
            Application.Current.Shutdown();
        }

        base.OnClosing(e);
    }

    private void OnModeChanged(AttachMode mode)
    {
        string msg = mode == AttachMode.Attached
            ? "Controllers attached: body gyro on DSU slot 0"
            : "Controllers detached: left on DSU slot 0, right on slot 1";
        _tray?.ShowBalloonTip(2000, "Motion source switched", msg, System.Windows.Forms.ToolTipIcon.None);
    }

    // ------------------------------------------------------------------ status

    private void RefreshStatus()
    {
        TxtController.Text = _engine.ControllerStatus;
        TxtMode.Text = _engine.Mode switch
        {
            AttachMode.Attached => $"Attached  (body gyro)   L: {_engine.LeftLink}  R: {_engine.RightLink}",
            AttachMode.Detached => $"Detached  (controller gyros)   L: {_engine.LeftLink}  R: {_engine.RightLink}",
            _ => "Detecting…",
        };
        TxtDs4.Text = _engine.PauseStatus.Length > 0 ? $"{_engine.Ds4Status} · paused: {_engine.PauseStatus}" : _engine.Ds4Status;
        TxtDsu.Text = _engine.DsuStatus;
        TxtHide.Text = _s.HideController ? _engine.HideStatus : "Off";
        TxtMotion.Text = _engine.Calibrating ? "Calibrating, keep everything still…" : _engine.MotionSummary;
        BtnCalibrate.IsEnabled = !_engine.Calibrating;

        if (Tabs.SelectedIndex == 2)
            TxtDiag.Text = _engine.Diagnostics();
    }

    // ------------------------------------------------------------------ options

    private void LoadOptions()
    {
        ChkDs4.IsChecked = _s.EmulateDs4;
        ChkHide.IsChecked = _s.HideController;
        ChkTouchDs4.IsChecked = _s.TouchpadToDs4;
        ChkPauseLs.IsChecked = _s.PauseInLegionSpace;
        ChkPauseMenu.IsChecked = _s.PauseWhenQuickMenuVisible;
        ChkPauseMenu.IsEnabled = _s.PauseInLegionSpace;
        ChkLegionGuard.IsChecked = _s.LegionShortcutGuard;
        ChkWakeGyro.IsChecked = _s.WakeGyrosWithLenovoDll;
        ChkWakeLs.IsChecked = _s.WakeWithLegionSpace;
        ChkCloseLs.IsChecked = _s.CloseLegionSpaceAfterWake;
        ChkCloseLs.IsEnabled = _s.WakeWithLegionSpace;
        ChkDsu.IsChecked = _s.DsuEnabled;
        TxtPort.Text = _s.DsuPort.ToString();
        CmbSide.SelectedIndex = _s.DetachedDs4Gyro == GyroSide.Left ? 0 : 1;
        CmbGyroStick.SelectedIndex = (int)_s.GyroToStick;
        CmbHoldButton.SelectedIndex = Math.Max(0, Array.IndexOf(HoldButtons, _s.GyroToStickHoldButton));
        SldSens.Value = _s.GyroToStickSensitivity;
        TxtSens.Text = _s.GyroToStickSensitivity.ToString("0.0");
        ChkInvertX.IsChecked = _s.GyroToStickInvertX;
        ChkInvertY.IsChecked = _s.GyroToStickInvertY;
        ChkBodyPitch.IsChecked = _s.FlipBodyPitch;
        ChkBodyYaw.IsChecked = _s.FlipBodyYaw;
        ChkBodyRoll.IsChecked = _s.FlipBodyRoll;
        ChkPadPitch.IsChecked = _s.FlipPadPitch;
        ChkPadYaw.IsChecked = _s.FlipPadYaw;
        ChkPadRoll.IsChecked = _s.FlipPadRoll;
        ChkStartMin.IsChecked = _s.StartMinimized;
        ChkCloseTray.IsChecked = _s.CloseToTray;
        CmbHoldButton.IsEnabled = _s.GyroToStick == GyroStickMode.WhileHolding;
    }

    private void Option_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        _s.EmulateDs4 = ChkDs4.IsChecked == true;
        _s.DsuEnabled = ChkDsu.IsChecked == true;
        _s.TouchpadToDs4 = ChkTouchDs4.IsChecked == true;
        _s.PauseInLegionSpace = ChkPauseLs.IsChecked == true;
        _s.PauseWhenQuickMenuVisible = ChkPauseMenu.IsChecked == true;
        ChkPauseMenu.IsEnabled = _s.PauseInLegionSpace;
        _s.LegionShortcutGuard = ChkLegionGuard.IsChecked == true;
        bool wakeWasOff = !_s.WakeGyrosWithLenovoDll;
        _s.WakeGyrosWithLenovoDll = ChkWakeGyro.IsChecked == true;
        _s.WakeWithLegionSpace = ChkWakeLs.IsChecked == true;
        _s.CloseLegionSpaceAfterWake = ChkCloseLs.IsChecked == true;
        ChkCloseLs.IsEnabled = _s.WakeWithLegionSpace;
        if (wakeWasOff && _s.WakeGyrosWithLenovoDll) _engine.WakeGyrosNow();
        _s.DetachedDs4Gyro = CmbSide.SelectedIndex == 0 ? GyroSide.Left : GyroSide.Right;
        _s.GyroToStick = (GyroStickMode)Math.Max(0, CmbGyroStick.SelectedIndex);
        if (CmbHoldButton.SelectedIndex >= 0)
            _s.GyroToStickHoldButton = HoldButtons[CmbHoldButton.SelectedIndex];
        _s.GyroToStickInvertX = ChkInvertX.IsChecked == true;
        _s.GyroToStickInvertY = ChkInvertY.IsChecked == true;
        _s.FlipBodyPitch = ChkBodyPitch.IsChecked == true;
        _s.FlipBodyYaw = ChkBodyYaw.IsChecked == true;
        _s.FlipBodyRoll = ChkBodyRoll.IsChecked == true;
        _s.FlipPadPitch = ChkPadPitch.IsChecked == true;
        _s.FlipPadYaw = ChkPadYaw.IsChecked == true;
        _s.FlipPadRoll = ChkPadRoll.IsChecked == true;
        _s.StartMinimized = ChkStartMin.IsChecked == true;
        _s.CloseToTray = ChkCloseTray.IsChecked == true;

        CmbHoldButton.IsEnabled = _s.GyroToStick == GyroStickMode.WhileHolding;
        _s.Save();
    }

    private void BtnWake_Click(object sender, RoutedEventArgs e) => _engine.WakeGyrosNow();

    private async void BtnReadLenovo_Click(object sender, RoutedEventArgs e)
    {
        BtnReadLenovo.IsEnabled = false;
        TxtLenovo.Text = "Asking the controllers…";
        string result = await System.Threading.Tasks.Task.Run(LenovoGyroWake.ReadState);
        TxtLenovo.Text = $"{DateTime.Now:HH:mm:ss}  {result}";
        BtnReadLenovo.IsEnabled = true;
    }

    private void ChkHide_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.HideController = ChkHide.IsChecked == true;
        _s.Save();
        _engine.RequestHide(); // hides or unhides to match the new setting
    }

    private void TxtPort_LostFocus(object sender, RoutedEventArgs e)
    {
        if (int.TryParse(TxtPort.Text, out int port) && port is >= 1024 and <= 65535)
        {
            _s.DsuPort = port;
            _s.Save();
        }
        TxtPort.Text = _s.DsuPort.ToString();
    }

    private void SldSens_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtSens is null) return;
        TxtSens.Text = SldSens.Value.ToString("0.0");
        if (_loading) return;
        _s.GyroToStickSensitivity = (float)SldSens.Value;
        _s.Save();
    }

    private void BtnCalibrate_Click(object sender, RoutedEventArgs e) => _engine.StartCalibration();

    private void BtnRecord_Click(object sender, RoutedEventArgs e) => _engine.RecordReportLog();

    private void BtnHcInit_Click(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(
            "This sends the same controller init Handheld Companion sends at every start (a controller reset, then gyro on).\n\n" +
            "It resets controller settings you made in Legion Space (remaps, deadzones, lighting). Continue?",
            "Controller init", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Yes)
            _engine.ResetControllersLikeHc();
    }

    // ------------------------------------------------------------------ mapping

    private void BuildMappingRows()
    {
        _rows.Clear();
        foreach (PadButton b in Enum.GetValues<PadButton>())
        {
            ButtonBinding bind = _s.Bindings.TryGetValue(b, out var x) ? x : ButtonBinding.Unbound();
            _rows.Add(new MappingRow(b, bind, CommitMapping));
        }
        MappingList.ItemsSource = _rows;
    }

    /// <summary>Copy-on-write: the engine thread always sees a complete dictionary.</summary>
    private void CommitMapping()
    {
        var map = new Dictionary<PadButton, ButtonBinding>();
        foreach (MappingRow r in _rows)
            map[r.Button] = r.ToBinding();
        _s.Bindings = map;
        _s.Save();
    }

    private void BtnResetMapping_Click(object sender, RoutedEventArgs e)
    {
        _s.Bindings = DefaultMapping.Create();
        _s.Save();
        BuildMappingRows();
    }

    private void KeyBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: MappingRow row }) return;

        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.None or Key.ImeProcessed or Key.DeadCharProcessed) return;
        e.Handled = true; // swallow Tab/arrows so they get bound instead of moving focus

        // a modifier on its own: wait for the main key (it is still bindable on its own, see below)
        bool isModifier = key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
                              or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin;

        KeyMods mods = KeyMods.None;
        ModifierKeys held = Keyboard.Modifiers;
        if (held.HasFlag(ModifierKeys.Control)) mods |= KeyMods.Ctrl;
        if (held.HasFlag(ModifierKeys.Shift)) mods |= KeyMods.Shift;
        if (held.HasFlag(ModifierKeys.Alt)) mods |= KeyMods.Alt;
        if (held.HasFlag(ModifierKeys.Windows)) mods |= KeyMods.Win;

        if (isModifier)
        {
            // bind the modifier key itself (e.g. plain Shift); pressing a main key next turns it into a combo
            row.SetKey(KeyInterop.VirtualKeyFromKey(key), KeyMods.None, key.ToString());
            return;
        }

        if (key == Key.Back && mods == KeyMods.None && row.HasMods)
        {
            row.SetKey(row.VirtualKey, KeyMods.None, null); // Backspace: drop the modifiers
            return;
        }

        row.SetKey(KeyInterop.VirtualKeyFromKey(key), mods, key.ToString());
    }
}

/// <summary>One row of the mapping list: a physical button and what it becomes.</summary>
public sealed class MappingRow : INotifyPropertyChanged
{
    private static readonly Ds4Button[] Ds4Targets = Enum.GetValues<Ds4Button>();

    // index 0 = none, 1..N = DS4 buttons, last = keyboard
    private static readonly List<string> TargetNames =
        new[] { "— nothing —" }
            .Concat(Ds4Targets.Select(t => "PS4: " + Ds4Label(t)))
            .Concat(new[] { "Keyboard key…" })
            .ToList();

    private static int KeyboardIndex => TargetNames.Count - 1;

    // second PS4 button of a combo: index 0 = none
    private static readonly List<string> AlsoNames =
        new[] { "+ nothing" }.Concat(Ds4Targets.Select(t => "+ " + Ds4Label(t))).ToList();

    private readonly Action _commit;
    private int _targetIndex;
    private int _alsoIndex;
    private int _vk;
    private KeyMods _mods;
    private string _keyBase;

    public MappingRow(PadButton button, ButtonBinding b, Action commit)
    {
        Button = button;
        _commit = commit;
        _vk = b.VirtualKey;
        _mods = b.Mods;
        _keyBase = b.VirtualKey > 0 ? KeyInterop.KeyFromVirtualKey(b.VirtualKey).ToString() : "";
        _alsoIndex = b.Ds4Also is Ds4Button also ? 1 + Array.IndexOf(Ds4Targets, also) : 0;
        _targetIndex = b.Kind switch
        {
            TargetKind.DS4 => 1 + Array.IndexOf(Ds4Targets, b.Ds4),
            TargetKind.Keyboard => KeyboardIndex,
            _ => 0,
        };
    }

    public PadButton Button { get; }
    public string Label => DefaultMapping.Label(Button);
    public List<string> Targets => TargetNames;

    public int TargetIndex
    {
        get => _targetIndex;
        set
        {
            if (value == _targetIndex || value < 0) return;
            _targetIndex = value;
            OnChanged();
            OnChanged(nameof(KeyBoxVisibility));
            OnChanged(nameof(AlsoVisibility));
            _commit();
        }
    }

    public List<string> AlsoTargets => AlsoNames;

    public int AlsoIndex
    {
        get => _alsoIndex;
        set
        {
            if (value == _alsoIndex || value < 0) return;
            _alsoIndex = value;
            OnChanged();
            _commit();
        }
    }

    public string KeyName => _vk > 0 ? _mods.Prefix() + _keyBase : "press a key";
    public bool HasMods => _mods != KeyMods.None;
    public int VirtualKey => _vk;

    public Visibility KeyBoxVisibility => _targetIndex == KeyboardIndex ? Visibility.Visible : Visibility.Hidden;
    public Visibility AlsoVisibility => _targetIndex >= 1 && _targetIndex <= Ds4Targets.Length ? Visibility.Visible : Visibility.Hidden;

    public void SetKey(int vk, KeyMods mods, string? name)
    {
        _vk = vk;
        _mods = mods;
        if (name is not null) _keyBase = name;
        OnChanged(nameof(KeyName));
        _commit();
    }

    public ButtonBinding ToBinding()
    {
        if (_targetIndex == KeyboardIndex)
            return new ButtonBinding { Kind = TargetKind.Keyboard, VirtualKey = _vk, Mods = _mods };
        if (_targetIndex >= 1 && _targetIndex <= Ds4Targets.Length)
        {
            var b = ButtonBinding.ToDs4(Ds4Targets[_targetIndex - 1]);
            if (_alsoIndex >= 1 && _alsoIndex <= Ds4Targets.Length)
                b.Ds4Also = Ds4Targets[_alsoIndex - 1];
            return b;
        }
        return ButtonBinding.Unbound();
    }

    private static string Ds4Label(Ds4Button t) => t switch
    {
        Ds4Button.TouchpadClick => "Touchpad click",
        Ds4Button.DPadUp => "D-pad up",
        Ds4Button.DPadDown => "D-pad down",
        Ds4Button.DPadLeft => "D-pad left",
        Ds4Button.DPadRight => "D-pad right",
        Ds4Button.L2 => "L2 (full press)",
        Ds4Button.R2 => "R2 (full press)",
        _ => t.ToString(),
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
