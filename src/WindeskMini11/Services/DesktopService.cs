using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace WindeskMini11.Services
{
    /// <summary>桌面图标显示状态控制、资源管理器重启、显示桌面。</summary>
    public static class DesktopService
    {
        private const int SW_HIDE = 0;
        private const int SW_SHOWNORMAL = 1;
        private const int SW_SHOW = 5;
        private const int SW_RESTORE = 9;

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string? className, string? windowName);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        /// <summary>定位桌面的 SysListView32（图标容器）。</summary>
        public static IntPtr FindDesktopListView()
        {
            var progman = FindWindow("Progman", null);
            var defView = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);

            if (defView == IntPtr.Zero)
            {
                // 开了壁纸幻灯片时，DefView 会挂在某个 WorkerW 下
                var found = IntPtr.Zero;
                EnumWindows((hWnd, _) =>
                {
                    var dv = FindWindowEx(hWnd, IntPtr.Zero, "SHELLDLL_DefView", null);
                    if (dv != IntPtr.Zero)
                    {
                        found = dv;
                        return false;
                    }

                    return true;
                }, IntPtr.Zero);
                defView = found;
            }

            if (defView == IntPtr.Zero) return IntPtr.Zero;

            var listView = FindWindowEx(defView, IntPtr.Zero, "SysListView32", "FolderView");
            if (listView == IntPtr.Zero)
                listView = FindWindowEx(defView, IntPtr.Zero, "SysListView32", null);

            return listView;
        }

        public static bool IconsVisible
        {
            get
            {
                var listView = FindDesktopListView();
                if (listView == IntPtr.Zero) return true; // 拿不到句柄时按“可见”处理
                return IsWindowVisible(listView);
            }
        }

        public static bool SetIconsVisible(bool visible)
        {
            var listView = FindDesktopListView();
            if (listView == IntPtr.Zero)
            {
                Log.Write("未找到桌面图标容器");
                return false;
            }

            ShowWindow(listView, visible ? SW_SHOW : SW_HIDE);
            StopTemporaryShow();
            SetClickWatch(!visible);
            Log.Write("桌面图标 -> " + (visible ? "显示" : "隐藏"));
            return true;
        }

        public static bool ToggleIcons()
        {
            var target = !IconsVisible;
            SetIconsVisible(target);
            return target;
        }

        /// <summary>确保桌面图标处于显示状态（退出时兜底）。</summary>
        public static void EnsureIconsVisible()
        {
            try
            {
                StopTemporaryShow();
                SetClickWatch(false);
                if (!IconsVisible) SetIconsVisible(true);
            }
            catch (Exception ex)
            {
                Log.Write("恢复桌面图标失败: " + ex.Message);
            }
        }

        // ===== 隐藏期间点击桌面临时显示 =====

        private const int WH_MOUSE_LL = 14;
        private const int WM_LBUTTONDOWN = 0x0201;
        private const int WM_RBUTTONDOWN = 0x0204;
        private const uint GA_ROOT = 2;

        /// <summary>点击桌面后图标保持显示的时间，到点自动隐藏回去。</summary>
        private static readonly TimeSpan TemporaryShowDuration = TimeSpan.FromMinutes(1);

        private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct MouseHookStruct
        {
            public int X;
            public int Y;
            public uint MouseData;
            public uint Flags;
            public uint Time;
            public IntPtr ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WinPoint
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string? lpModuleName);

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(WinPoint point);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int maxCount);

        private static LowLevelMouseProc? _mouseProc;
        private static IntPtr _mouseHook = IntPtr.Zero;
        private static DispatcherTimer? _temporaryTimer;

        /// <summary>图标隐藏时才挂鼠标钩子，用户点桌面就把图标亮出来。</summary>
        private static void SetClickWatch(bool watch)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null) return;

            if (!dispatcher.CheckAccess())
            {
                dispatcher.BeginInvoke(new Action(() => SetClickWatch(watch)));
                return;
            }

            if (!watch)
            {
                UninstallClickHook();
                return;
            }

            if (_mouseHook != IntPtr.Zero) return;

            _mouseProc ??= MouseHookCallback;
            _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, GetModuleHandle(null), 0);
            if (_mouseHook == IntPtr.Zero)
            {
                Log.Write("桌面点击监听安装失败: " + Marshal.GetLastWin32Error());
            }
            else
            {
                Log.Write("桌面点击监听已安装");
            }
        }

        private static void UninstallClickHook()
        {
            if (_mouseHook == IntPtr.Zero) return;

            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
            Log.Write("桌面点击监听已卸载");
        }

        private static IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                var message = wParam.ToInt32();
                if (message is WM_LBUTTONDOWN or WM_RBUTTONDOWN)
                {
                    try
                    {
                        var info = Marshal.PtrToStructure<MouseHookStruct>(lParam);
                        if (IsDesktopPoint(info.X, info.Y))
                        {
                            // 钩子回调要尽快返回，窗口操作丢回 UI 线程
                            Application.Current?.Dispatcher.BeginInvoke(new Action(ShowTemporarily));
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Write("桌面点击处理失败: " + ex.Message);
                    }
                }
            }

            return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        /// <summary>点在桌面空白处：没命中任何窗口，或命中的是桌面本身。</summary>
        private static bool IsDesktopPoint(int x, int y)
        {
            var hit = WindowFromPoint(new WinPoint { X = x, Y = y });
            if (hit == IntPtr.Zero) return true;

            var root = GetAncestor(hit, GA_ROOT);
            var sb = new StringBuilder(64);
            GetClassName(root, sb, sb.Capacity);
            var cls = sb.ToString();
            return cls == "Progman" || cls == "WorkerW";
        }

        private static void ShowTemporarily()
        {
            try
            {
                var listView = FindDesktopListView();
                if (listView == IntPtr.Zero) return;

                // 已经显示着（含临时显示期间）就不再延长计时，按第一次点击算满 1 分钟
                if (IsWindowVisible(listView)) return;

                ShowWindow(listView, SW_SHOW);
                Log.Write("点击桌面：图标临时显示 " + (int)TemporaryShowDuration.TotalMinutes + " 分钟");
                AppCore.RaiseDesktopStateChanged();

                _temporaryTimer ??= CreateTemporaryTimer();
                _temporaryTimer.Stop();
                _temporaryTimer.Start();
            }
            catch (Exception ex)
            {
                Log.Write("临时显示桌面图标失败: " + ex.Message);
            }
        }

        private static DispatcherTimer CreateTemporaryTimer()
        {
            var timer = new DispatcherTimer { Interval = TemporaryShowDuration };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                try
                {
                    var listView = FindDesktopListView();
                    if (listView != IntPtr.Zero) ShowWindow(listView, SW_HIDE);

                    Log.Write("临时显示结束，桌面图标重新隐藏");
                    AppCore.RaiseDesktopStateChanged();
                }
                catch (Exception ex)
                {
                    Log.Write("恢复隐藏桌面图标失败: " + ex.Message);
                }
            };
            return timer;
        }

        private static void StopTemporaryShow()
        {
            _temporaryTimer?.Stop();
        }

        /// <summary>模拟 Win + D 显示桌面。</summary>
        public static void ShowDesktop()
        {
            const byte VK_LWIN = 0x5B;
            const byte VK_D = 0x44;
            const uint KEYEVENTF_KEYUP = 0x0002;

            keybd_event(VK_LWIN, 0, 0, UIntPtr.Zero);
            keybd_event(VK_D, 0, 0, UIntPtr.Zero);
            keybd_event(VK_D, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            keybd_event(VK_LWIN, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        }

        public static async Task<bool> RestartExplorerAsync()
        {
            var wasHidden = !IconsVisible;
            try
            {
                await StopExplorerAsync();
                await EnsureExplorerRunningAsync();

                await WaitForDesktopAsync(wasHidden);
                return true;
            }
            catch (Exception ex)
            {
                Log.Write("重启资源管理器失败: " + ex);
                return false;
            }
        }

        public static async Task<bool> ClearIconCacheAsync()
        {
            var wasHidden = !IconsVisible;
            try
            {
                // 必须等 explorer 真正退出再删，否则文件仍被占用：
                // 删不掉时缓存会被半途重写，桌面图标就会串成别的程序的图标。
                await StopExplorerAsync();

                var existed = 0;
                var deleted = 0;

                foreach (var file in CollectIconCacheFiles())
                {
                    existed++;
                    try
                    {
                        File.SetAttributes(file, FileAttributes.Normal);
                        File.Delete(file);

                        if (!File.Exists(file))
                        {
                            deleted++;
                            Log.Write("已删除图标缓存: " + file);
                        }
                        else
                        {
                            Log.Write("图标缓存仍存在（未真正删除）: " + file);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Write("删除图标缓存失败 " + file + " : " + ex.Message);
                    }
                }

                Log.Write("图标缓存清理结果: " + deleted + "/" + existed);

                if (Process.GetProcessesByName("explorer").Length == 0)
                {
                    await EnsureExplorerRunningAsync();
                }

                await WaitForDesktopAsync(wasHidden);

                // 有文件没删掉就不要谎报成功，让上层提示用户
                return existed == 0 || deleted == existed;
            }
            catch (Exception ex)
            {
                Log.Write("清理图标缓存失败: " + ex);
                return false;
            }
        }

        /// <summary>循环结束 explorer，直到进程真正归零（系统可能自动拉起）。</summary>
        private static async Task StopExplorerAsync()
        {
            for (var attempt = 0; attempt < 12; attempt++)
            {
                var procs = Process.GetProcessesByName("explorer");
                if (procs.Length == 0) return;

                foreach (var p in procs)
                {
                    try
                    {
                        p.Kill(true);
                        p.WaitForExit(1500);
                    }
                    catch (Exception ex)
                    {
                        Log.Write("结束 explorer 失败: " + ex.Message);
                    }
                    finally
                    {
                        p.Dispose();
                    }
                }

                await Task.Delay(250);
            }

            Log.Write("结束 explorer 超时，剩余 " + Process.GetProcessesByName("explorer").Length + " 个");
        }

        private static IEnumerable<string> CollectIconCacheFiles()
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var list = new List<string>();

            var legacy = Path.Combine(localAppData, "IconCache.db");
            if (File.Exists(legacy)) list.Add(legacy);

            var cacheDir = Path.Combine(localAppData, "Microsoft", "Windows", "Explorer");
            if (Directory.Exists(cacheDir))
            {
                foreach (var f in Directory.GetFiles(cacheDir, "iconcache*.db"))
                    list.Add(f);
            }

            return list;
        }

        private static async Task<bool> EnsureExplorerRunningAsync()
        {
            for (var i = 0; i < 20; i++)
            {
                await Task.Delay(200);
                if (Process.GetProcessesByName("explorer").Length > 0) return true;
            }

            try
            {
                Log.Write("资源管理器未自动重启，手动启动");
                Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Log.Write("启动资源管理器失败: " + ex.Message);
            }

            return false;
        }

        private static async Task WaitForDesktopAsync(bool restoreHidden)
        {
            for (var i = 0; i < 60; i++)
            {
                await Task.Delay(200);
                if (FindDesktopListView() != IntPtr.Zero) break;
            }

            if (!restoreHidden) return;

            await Task.Delay(500);
            SetIconsVisible(false);
        }

        public static bool ActivateWindowByTitle(string title)
        {
            var hwnd = FindWindow(null, title);
            if (hwnd == IntPtr.Zero) return false;

            ShowWindow(hwnd, SW_SHOW);
            ShowWindow(hwnd, SW_RESTORE);
            SetForegroundWindow(hwnd);
            return true;
        }

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);
    }
}
