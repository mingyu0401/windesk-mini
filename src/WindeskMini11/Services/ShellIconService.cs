using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace WindeskMini11.Services
{
    /// <summary>
    /// 通过 Shell Icons 覆盖系统图标槽位，实现“去箭头 / 去盾牌”。
    /// 29 = 快捷方式链接覆盖图标（小箭头），77 = 用户账户控制覆盖图标（小盾牌）。
    ///
    /// 写入策略：同时写 HKLM（系统级，需管理员）与 HKCU（用户级，作为兜底）。
    /// HKCU 优先级高于 HKLM，所以关闭时必须两边一起删，否则会残留用户级覆盖。
    /// </summary>
    public static class ShellIconService
    {
        public const string KeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Shell Icons";
        public const string PerUserKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Icons";

        public const string ArrowValueName = "29";
        public const string ShieldValueName = "77";

        private static string? _blankIconPath;

        /// <summary>透明图标的落盘位置（注册表指向它）。</summary>
        public static string BlankIconPath
        {
            get
            {
                if (_blankIconPath != null) return _blankIconPath;

                var preferred = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Blank.ico");

                try
                {
                    EnsureIconFile(preferred);
                    _blankIconPath = preferred;
                }
                catch (Exception ex)
                {
                    Log.Write("写入系统目录失败，改用用户目录: " + ex.Message);
                    var fallback = Path.Combine(AppConfig.Dir, "Blank.ico");
                    Directory.CreateDirectory(AppConfig.Dir);
                    EnsureIconFile(fallback);
                    _blankIconPath = fallback;
                }

                return _blankIconPath;
            }
        }

        /// <summary>确保目标位置存在当前格式的透明图标；旧格式会先备份再替换。</summary>
        private static void EnsureIconFile(string target)
        {
            if (File.Exists(target))
            {
                var existing = File.ReadAllBytes(target);
                if (BlankIconFactory.IsCurrentFormat(existing))
                {
                    return; // 已是可用格式
                }

                BackupExisting(target);
            }

            var bytes = BlankIconFactory.Build();
            File.WriteAllBytes(target, bytes);

            var check = File.ReadAllBytes(target);
            if (!BlankIconFactory.IsCurrentFormat(check))
            {
                throw new InvalidOperationException("透明图标写入校验失败: " + target);
            }

            Log.Write("已写入透明图标: " + target + " (" + check.Length + " 字节)");
        }

        private static void BackupExisting(string target)
        {
            try
            {
                var backupDir = Path.Combine(AppConfig.Dir, "backup");
                Directory.CreateDirectory(backupDir);
                var backup = Path.Combine(backupDir, Path.GetFileNameWithoutExtension(target) + ".orig.ico");
                if (!File.Exists(backup))
                {
                    File.Copy(target, backup);
                    Log.Write("已备份原图标: " + backup);
                }
            }
            catch (Exception ex)
            {
                Log.Write("备份原图标失败（继续覆盖）: " + ex.Message);
            }
        }

        /// <summary>覆盖槽位使用程序生成的透明图标；shell32.dll,50 在部分系统上会被画成黑方块。</summary>
        public static string OverlayIconValue => BlankIconPath;

        public static string ShieldIconValue => OverlayIconValue;

        /// <summary>旧版本写入过的坏覆盖值，启动时自愈掉，避免开机画成黑块。</summary>
        private static readonly string[] KnownBadOverlayValues =
        {
            "shell32.dll,50",
            "imageres.dll,197"
        };

        /// <summary>启动时自愈：清掉叠加槽里的旧坏值，并确保透明图标文件是当前格式。</summary>
        public static void RepairIconFileIfNeeded()
        {
            try
            {
                EnsureIconFile(BlankIconPath);
            }
            catch (Exception ex)
            {
                Log.Write("自愈透明图标文件失败: " + ex.Message);
            }

            try
            {
                var arrowNeedsReset = NeedsOverlayReset(ArrowValueName);
                var shieldNeedsReset = NeedsOverlayReset(ShieldValueName);
                if (!arrowNeedsReset && !shieldNeedsReset) return;

                if (arrowNeedsReset) ClearOverlay(ArrowValueName);
                if (shieldNeedsReset) ClearOverlay(ShieldValueName);
            }
            catch (Exception ex)
            {
                Log.Write("自愈图标设置失败: " + ex.Message);
            }
        }

        /// <summary>当前覆盖值是否属于已知会画黑块 / 被 Shell 拒绝的写法。</summary>
        private static bool NeedsOverlayReset(string valueName)
        {
            var value = ReadValue(valueName);
            if (string.IsNullOrWhiteSpace(value)) return false;

            foreach (var bad in KnownBadOverlayValues)
            {
                if (value.Contains(bad, StringComparison.OrdinalIgnoreCase)) return true;
            }

            // 指向旧格式 Blank.ico（1bpp、Alpha 全 0、缺帧）的值也要清
            if (value.EndsWith("Blank.ico", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    return !BlankIconFactory.IsCurrentFormat(File.ReadAllBytes(value));
                }
                catch
                {
                    return true; // 指向的文件不存在 / 读不了，也清掉
                }
            }

            return false;
        }

        /// <summary>只删除两个 hive 里的覆盖值，不重建注册表覆盖。</summary>
        private static void ClearOverlay(string valueName)
        {
            var changed = false;

            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(KeyPath, true);
                if (key?.GetValue(valueName) != null)
                {
                    key.DeleteValue(valueName, false);
                    changed = true;
                }
            }
            catch (Exception ex)
            {
                Log.Write("清理 HKLM Shell Icons\\" + valueName + " 失败: " + ex.Message);
            }

            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(PerUserKeyPath, true);
                if (key?.GetValue(valueName) != null)
                {
                    key.DeleteValue(valueName, false);
                    changed = true;
                }
            }
            catch (Exception ex)
            {
                Log.Write("清理 HKCU Shell Icons\\" + valueName + " 失败: " + ex.Message);
            }

            if (!changed) return;

            Log.Write("已清除有问题的 Shell Icons\\" + valueName + " 覆盖（恢复系统默认叠加层）");
            AppCore.Config.RemoveShortcutArrow = IsArrowRemoved();
            AppCore.Config.RemoveShieldOverlay = IsShieldRemoved();
            AppCore.Save();
            NotifyShell();
        }

        public static bool IsArrowRemoved()
        {
            return !string.IsNullOrWhiteSpace(ReadValue(ArrowValueName));
        }

        public static bool IsShieldRemoved()
        {
            return !string.IsNullOrWhiteSpace(ReadValue(ShieldValueName));
        }

        public static string? ReadValue(string name)
        {
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(KeyPath))
                {
                    if (key?.GetValue(name) is string machine && !string.IsNullOrWhiteSpace(machine))
                        return machine;
                }
            }
            catch (Exception ex)
            {
                Log.Write("读取 HKLM Shell Icons 失败: " + ex.Message);
            }

            try
            {
                using var userKey = Registry.CurrentUser.OpenSubKey(PerUserKeyPath);
                return userKey?.GetValue(name) as string;
            }
            catch (Exception ex)
            {
                Log.Write("读取 HKCU Shell Icons 失败: " + ex.Message);
                return null;
            }
        }

        public static void SetArrowRemoved(bool removed)
        {
            SetOverlay(ArrowValueName, removed, OverlayIconValue);
        }

        public static void SetShieldRemoved(bool removed)
        {
            SetOverlay(ShieldValueName, removed, ShieldIconValue);
        }

        private static void SetOverlay(string valueName, bool removed, string iconValue)
        {
            var machineOk = false;
            var userOk = false;

            try
            {
                using var key = Registry.LocalMachine.CreateSubKey(KeyPath, true);
                if (key != null)
                {
                    if (removed) key.SetValue(valueName, iconValue, RegistryValueKind.String);
                    else key.DeleteValue(valueName, false);
                    machineOk = true;
                }
            }
            catch (Exception ex)
            {
                Log.Write("写入 HKLM Shell Icons\\" + valueName + " 失败: " + ex.Message);
            }

            try
            {
                using var userKey = Registry.CurrentUser.CreateSubKey(PerUserKeyPath, true);
                if (userKey != null)
                {
                    if (removed) userKey.SetValue(valueName, iconValue, RegistryValueKind.String);
                    else userKey.DeleteValue(valueName, false);
                    userOk = true;
                }
            }
            catch (Exception ex)
            {
                Log.Write("写入 HKCU Shell Icons\\" + valueName + " 失败: " + ex.Message);
            }

            if (!machineOk && !userOk)
            {
                throw new InvalidOperationException("无法写入注册表（系统级与用户级都失败）");
            }

            Log.Write((removed ? "设置" : "删除") + " Shell Icons\\" + valueName +
                      (machineOk ? " [HKLM]" : string.Empty) +
                      (userOk ? " [HKCU]" : string.Empty) +
                      (removed ? " = " + iconValue : string.Empty));

            NotifyShell();
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

        private const int SHCNE_ASSOCCHANGED = 0x08000000;
        private const uint SHCNF_IDLIST = 0x0000;
        private const uint SHCNF_FLUSH = 0x1000;

        public static void NotifyShell()
        {
            try
            {
                SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST | SHCNF_FLUSH, IntPtr.Zero, IntPtr.Zero);
            }
            catch (Exception ex)
            {
                Log.Write("通知外壳刷新失败: " + ex.Message);
            }
        }
    }
}
