using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using UnlockServer;
using UnlockServer.Models;
using UnlockServer.ViewModels;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;

namespace UnlockServer.Views
{
    /// <summary>
    /// MainWindow.xaml 的交互逻辑
    /// </summary>
    public partial class MainWindow : Window
    {
        private readonly MainViewModel _viewModel;
        private NotifyIcon _notifyIcon;
        private System.Drawing.Icon _appTrayIcon;
        private TaskbarStatusWindow _taskbarWindow;
        private ToolStripMenuItem _taskbarWindowItem;
        private ToolStripMenuItem _logItem;
        private bool _syncingTaskbarMenu;
        private readonly List<ToolStripMenuItem> _trayStatusItems = new List<ToolStripMenuItem>();
        private ToolStripSeparator _trayStatusSeparator;
        private bool _isExiting;
        private bool _readyToClose;
        private bool _trayTipShown;

        public MainWindow(AppSettings settings)
        {
            InitializeComponent();

            WanClient.reloadConfig();

            _viewModel = new MainViewModel(settings);
            DataContext = _viewModel;

            // 订阅 ViewModel 事件
            _viewModel.OnRequestSearchDevice += ViewModel_OnRequestSearchDevice;
            _viewModel.PropertyChanged += ViewModel_PropertyChanged;

            // 初始化系统托盘
            InitializeNotifyIcon();
            _viewModel.Settings.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(AppSettings.ShowTaskbarStatus) ||
                    e.PropertyName == nameof(AppSettings.LowBatteryPercent))
                    UpdateTaskbarWindow();
            };

            PasswordBox.Password = _viewModel.Settings.Password;
            _viewModel.Settings.PropertyChanged += Settings_PropertyChanged;

            Loaded += MainWindow_Loaded;
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            UpdateStatusLayout();
            _viewModel.Initialize();

            // 如果是隐藏启动，直接最小化到托盘
            if (App.IsHideRun)
            {
                Hide();
            }
        }

        private void DeviceNameBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            var box = sender as System.Windows.Controls.TextBox;
            if (box == null || box.Visibility != Visibility.Visible) return;
            box.Dispatcher.BeginInvoke(new Action(() =>
            {
                box.Focus();
                box.SelectAll();
            }), DispatcherPriority.Input);
        }

        private void DeviceNameBox_LostFocus(object sender, RoutedEventArgs e)
        {
            var box = sender as FrameworkElement;
            if (box?.DataContext is BoundDevice device)
                _viewModel.CommitRename(device);
        }

        private void ViewModel_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MainViewModel.CurrentRssi))
                Dispatcher.BeginInvoke(new Action(UpdateStatusLayout));
            if (e.PropertyName == nameof(MainViewModel.CurrentRssi) ||
                e.PropertyName == nameof(MainViewModel.StatusText) ||
                e.PropertyName == nameof(MainViewModel.IsMonitoring) ||
                e.PropertyName == nameof(MainViewModel.IsDeviceInRange))
                UpdateTrayStatus();
        }

        private void StatusTextHost_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (e.WidthChanged)
                UpdateStatusLayout();
        }

        private void UpdateStatusLayout()
        {
            if (CurrentStatusText == null) return;
            var text = _viewModel.CurrentRssi ?? "";
            var width = StatusTextHost.ActualWidth;
            if (width <= 0 || MeasureStatus(text) <= width)
            {
                CurrentStatusText.Text = text;
                return;
            }

            const string separator = "  ·  ";
            var split = text.IndexOf(separator, StringComparison.Ordinal);
            if (split <= 0)
            {
                CurrentStatusText.Text = text;
                return;
            }

            var line1 = text.Substring(0, split).TrimEnd();
            var line2 = text.Substring(split + separator.Length).Trim();
            CurrentStatusText.Text = line1 + Environment.NewLine + line2;
        }

        private double MeasureStatus(string text)
        {
            var formatted = new FormattedText(
                text ?? "",
                CultureInfo.CurrentUICulture,
                System.Windows.FlowDirection.LeftToRight,
                new Typeface(CurrentStatusText.FontFamily, CurrentStatusText.FontStyle, CurrentStatusText.FontWeight, CurrentStatusText.FontStretch),
                CurrentStatusText.FontSize,
                Brushes.Black,
                VisualTreeHelper.GetDpi(CurrentStatusText).PixelsPerDip);
            return formatted.Width;
        }

        private void InitializeNotifyIcon()
        {
            _appTrayIcon = System.Drawing.Icon.ExtractAssociatedIcon(
                System.Reflection.Assembly.GetExecutingAssembly().Location);
            _notifyIcon = new NotifyIcon
            {
                Icon = _appTrayIcon,
                Visible = true
            };

            // 双击托盘图标显示窗口
            _notifyIcon.DoubleClick += (s, e) => ShowMainWindow();

            // 右键菜单
            var contextMenu = new ContextMenuStrip();
            contextMenu.Opening += (s, e) => UpdateTrayStatus();

            _trayStatusSeparator = new ToolStripSeparator();
            contextMenu.Items.Add(_trayStatusSeparator);

            _taskbarWindowItem = new ToolStripMenuItem("显示任务栏窗口") { CheckOnClick = true };
            _syncingTaskbarMenu = true;
            _taskbarWindowItem.Checked = _viewModel.Settings.ShowTaskbarStatus;
            _syncingTaskbarMenu = false;
            _taskbarWindowItem.Click += (s, e) =>
            {
                if (_syncingTaskbarMenu) return;
                _viewModel.Settings.ShowTaskbarStatus = _taskbarWindowItem.Checked;
                UpdateTaskbarWindow();
            };
            contextMenu.Items.Add(_taskbarWindowItem);

            _logItem = new ToolStripMenuItem("记录日志") { CheckOnClick = true };
            _syncingTaskbarMenu = true;
            _logItem.Checked = _viewModel.Settings.EnableLog;
            _syncingTaskbarMenu = false;
            _logItem.Click += (s, e) =>
            {
                if (_syncingTaskbarMenu) return;
                _viewModel.Settings.EnableLog = _logItem.Checked;
            };
            contextMenu.Items.Add(_logItem);

            var showItem = new ToolStripMenuItem("显示主窗口");
            showItem.Click += (s, e) => ShowMainWindow();
            contextMenu.Items.Add(showItem);

            var lockItem = new ToolStripMenuItem("立即锁屏");
            lockItem.Click += (s, e) => _viewModel.LockScreenCommand.Execute(null);
            contextMenu.Items.Add(lockItem);

            contextMenu.Items.Add(new ToolStripSeparator());

            var hideItem = new ToolStripMenuItem("隐藏到托盘");
            hideItem.Click += (s, e) => Hide();
            contextMenu.Items.Add(hideItem);

            var exitItem = new ToolStripMenuItem("退出");
            exitItem.Click += (s, e) =>
            {
                if (MessageDialog.ShowConfirm("是否退出程序？"))
                {
                    ExitApplication();
                }
            };
            contextMenu.Items.Add(exitItem);

            _notifyIcon.ContextMenuStrip = contextMenu;
            AllowTaskbarCreatedMessage();
            _taskbarWindow = new TaskbarStatusWindow(ShowMainWindow, ShowTaskbarMenu, CloseTaskbarMenu);
            UpdateTrayStatus();
        }

        private void ShowTaskbarMenu(System.Drawing.Point point)
        {
            var menu = _notifyIcon?.ContextMenuStrip;
            if (menu == null) return;
            var owner = NotifyIconWindow();
            if (owner != IntPtr.Zero)
                SetForegroundWindow(owner);
            menu.Show(point);
            if (owner != IntPtr.Zero)
                PostMessage(owner, 0, IntPtr.Zero, IntPtr.Zero);
        }

        private bool CloseTaskbarMenu()
        {
            var menu = _notifyIcon?.ContextMenuStrip;
            if (menu == null || !menu.Visible) return false;
            menu.Close();
            return true;
        }

        private IntPtr NotifyIconWindow()
        {
            if (_notifyIcon == null) return IntPtr.Zero;
            var field = typeof(NotifyIcon).GetField("window", BindingFlags.Instance | BindingFlags.NonPublic);
            var native = field == null ? null : field.GetValue(_notifyIcon) as NativeWindow;
            return native == null ? IntPtr.Zero : native.Handle;
        }

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint RegisterWindowMessage(string lpString);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool ChangeWindowMessageFilter(uint message, uint dwFlag);

        private static void AllowTaskbarCreatedMessage()
        {
            var message = RegisterWindowMessage("TaskbarCreated");
            if (message != 0)
                ChangeWindowMessageFilter(message, 1);
        }

        private string TrayStateText()
        {
            var state = _viewModel.StatusText;
            return string.IsNullOrWhiteSpace(state) ? "蓝牙解锁" : state.Trim();
        }

        private List<string> BuildTrayMenuLines()
        {
            var lines = new List<string> { TrayStateText() };
            var detail = _viewModel.CurrentRssi;
            if (string.IsNullOrWhiteSpace(detail) || detail == "--")
                return lines;

            const string separator = "  ·  ";
            var split = detail.IndexOf(separator, StringComparison.Ordinal);
            if (split <= 0)
            {
                lines.Add(detail.Trim());
                return lines;
            }

            lines.Add(detail.Substring(0, split).Trim());
            var rest = detail.Substring(split + separator.Length).Trim();
            if (rest.Length > 0)
                lines.Add(rest);
            return lines;
        }

        private string BuildTrayTip()
        {
            var detail = _viewModel.CurrentRssi;
            if (string.IsNullOrWhiteSpace(detail) || detail == "--")
                return TrayStateText();
            return TrayStateText() + "  ·  " + detail.Trim();
        }

        private void UpdateTrayStatus()
        {
            if (_notifyIcon?.ContextMenuStrip == null || _trayStatusSeparator == null) return;
            var lines = BuildTrayMenuLines();
            var menu = _notifyIcon.ContextMenuStrip;
            while (_trayStatusItems.Count < lines.Count)
            {
                var item = new ToolStripMenuItem { Enabled = false };
                menu.Items.Insert(menu.Items.IndexOf(_trayStatusSeparator), item);
                _trayStatusItems.Add(item);
            }
            for (var i = 0; i < _trayStatusItems.Count; i++)
            {
                var show = i < lines.Count;
                _trayStatusItems[i].Available = show;
                if (show)
                    _trayStatusItems[i].Text = lines[i];
            }

            var tip = BuildTrayTip();
            const int maxTipLength = 63;
            if (tip.Length > maxTipLength)
                tip = tip.Substring(0, maxTipLength - 1) + "…";
            _notifyIcon.Text = tip;
            if (_logItem != null && _logItem.Checked != _viewModel.Settings.EnableLog)
            {
                _syncingTaskbarMenu = true;
                _logItem.Checked = _viewModel.Settings.EnableLog;
                _syncingTaskbarMenu = false;
            }
            UpdateTaskbarWindow();
        }

        private void UpdateTaskbarWindow()
        {
            if (_taskbarWindow == null) return;
            if (_taskbarWindowItem != null && _taskbarWindowItem.Checked != _viewModel.Settings.ShowTaskbarStatus)
            {
                _syncingTaskbarMenu = true;
                _taskbarWindowItem.Checked = _viewModel.Settings.ShowTaskbarStatus;
                _syncingTaskbarMenu = false;
            }
            var devices = new List<TaskbarStatusText.Device>(_viewModel.BoundDevices.Count);
            foreach (var device in _viewModel.BoundDevices)
            {
                if (device == null) continue;
                devices.Add(new TaskbarStatusText.Device
                {
                    Enabled = device.Enabled,
                    Name = device.DisplayName,
                    Percent = device.BatteryPercent,
                    Charge = device.ChargeState,
                    Rssi = device.Rssi
                });
            }
            var status = TaskbarStatusText.Describe(
                _viewModel.Settings.ShowTaskbarStatus,
                _viewModel.IsMonitoring,
                _viewModel.StatusText,
                _viewModel.IsDeviceInRange,
                _viewModel.CurrentRssi,
                _viewModel.Settings.LowBatteryPercent,
                devices);
            _taskbarWindow.Apply(status);
            if (_notifyIcon != null && !_isExiting)
                _notifyIcon.Visible = !_taskbarWindow.IsShown;
        }

        private void DisposeTray()
        {
            if (_taskbarWindow != null)
            {
                _taskbarWindow.Dispose();
                _taskbarWindow = null;
            }
            if (_notifyIcon == null) return;
            var current = _notifyIcon.Icon;
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _notifyIcon = null;
            if (_appTrayIcon != null && !ReferenceEquals(_appTrayIcon, current))
                _appTrayIcon.Dispose();
            _appTrayIcon = null;
        }

        private void HideToTray()
        {
            Hide();
            if (_trayTipShown) return;
            _trayTipShown = true;
            ToastService.Show(_notifyIcon != null && _notifyIcon.Visible
                ? "已放到托盘，双击图标可打开"
                : "已隐藏，单击任务栏状态可打开");
        }

        private void ShowMainWindow()
        {
            if (_isExiting) return;
            Show();
            WindowState = WindowState.Normal;
            Activate();
            Topmost = true;
            Topmost = false;
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            if (_readyToClose) return;
            e.Cancel = true;
            if (!_isExiting) HideToTray();
        }

        private async void ExitApplication()
        {
            if (_isExiting) return;
            _isExiting = true;
            IsEnabled = false;
            _notifyIcon.Visible = false;
            try
            {
                await _viewModel.CleanupAsync();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine($"退出前清理解锁请求失败: {ex.Message}");
                _isExiting = false;
                IsEnabled = true;
                UpdateTaskbarWindow();
                MessageDialog.ShowError("未能完成解锁请求清理，请重试退出。");
                return;
            }
            _readyToClose = true;
            DisposeTray();
            Application.Current.Shutdown();
        }

        #region 无边框窗口控制

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2)
            {
                // 双击标题栏不做任何事（无边框窗口不支持最大化）
            }
            else
            {
                DragMove();
            }
        }

        private void MinimizeButton_Click(object sender, RoutedEventArgs e)
        {
            HideToTray();
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        #endregion

        #region ViewModel 事件处理

        private void ViewModel_OnRequestSearchDevice(object sender, int bluetoothType)
        {
            var deviceListWindow = new DeviceListWindow(bluetoothType, _viewModel.Settings.DeviceAddress,
                _viewModel.Settings.PresenceTimeout)
            {
                Owner = this
            };

            if (deviceListWindow.ShowDialog() == true)
            {
                _viewModel.AddBoundDevice(deviceListWindow.SelectedAddress, deviceListWindow.SelectedBluetoothType);
            }
        }

        #endregion

        #region UI 事件处理

        private void Settings_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(AppSettings.Password)) return;
            var password = _viewModel.Settings.Password ?? "";
            if (PasswordBox.Password == password) return;
            PasswordBox.Password = password;
        }

        private void PasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
        {
            if (_viewModel?.Settings != null)
            {
                _viewModel.Settings.Password = PasswordBox.Password;
            }
        }

        #endregion
    }
}
