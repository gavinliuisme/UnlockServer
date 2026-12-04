using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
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
        private System.Drawing.Icon _awayTrayIcon;
        private System.Drawing.Icon _generatedTrayIcon;
        private string _trayIconKey;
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
            UpdateTrayStatus();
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
            UpdateTrayIcon();
        }

        private bool UseAppTrayIcon()
        {
            if (!_viewModel.IsMonitoring) return true;
            var state = _viewModel.StatusText;
            return state == "已停止" || state == "就绪" || state == "待设置";
        }

        private string TrayIconKey()
        {
            if (UseAppTrayIcon()) return "app";
            if (!_viewModel.IsDeviceInRange) return "away";

            BoundDevice batteryDevice = null;
            var batteryCount = 0;
            foreach (var device in _viewModel.BoundDevices)
            {
                if (device == null || !device.Enabled || !device.HasBattery) continue;
                batteryCount++;
                batteryDevice = device;
                if (batteryCount > 1) break;
            }
            if (batteryCount == 1)
            {
                var percent = batteryDevice.BatteryPercent.Value;
                if (percent >= 100 || batteryDevice.ChargeState == 2) return "full:" + percent;
                if (batteryDevice.ChargeState == 0) return "idle:" + percent;
                if (batteryDevice.ChargeState == 1) return "charge:" + percent;
            }
            return "app";
        }

        private void UpdateTrayIcon()
        {
            if (_notifyIcon == null || _appTrayIcon == null) return;
            var key = TrayIconKey();
            if (key == _trayIconKey) return;
            _trayIconKey = key;
            if (key == "app" || key == "away")
            {
                var target = key == "away" ? AwayTrayIcon() : _appTrayIcon;
                var previous = _generatedTrayIcon;
                _generatedTrayIcon = null;
                _notifyIcon.Icon = target;
                if (previous != null) previous.Dispose();
                return;
            }

            var created = TrayIconPainter.Create(key);
            var old = _generatedTrayIcon;
            _generatedTrayIcon = created;
            _notifyIcon.Icon = created;
            if (old != null) old.Dispose();
        }

        private System.Drawing.Icon AwayTrayIcon()
        {
            if (_awayTrayIcon == null)
                _awayTrayIcon = TrayIconPainter.GrayMainColor(_appTrayIcon);
            return _awayTrayIcon;
        }

        private void DisposeTray()
        {
            if (_notifyIcon == null) return;
            var current = _notifyIcon.Icon;
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _notifyIcon = null;
            if (_appTrayIcon != null && !ReferenceEquals(_appTrayIcon, current))
                _appTrayIcon.Dispose();
            _appTrayIcon = null;
            if (_awayTrayIcon != null && !ReferenceEquals(_awayTrayIcon, current))
                _awayTrayIcon.Dispose();
            _awayTrayIcon = null;
            if (_generatedTrayIcon != null && !ReferenceEquals(_generatedTrayIcon, current))
                _generatedTrayIcon.Dispose();
            _generatedTrayIcon = null;
            _trayIconKey = null;
        }

        private void HideToTray()
        {
            Hide();
            if (_trayTipShown) return;
            _trayTipShown = true;
            ToastService.Show("已放到托盘，双击图标可打开");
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
                _notifyIcon.Visible = true;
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
