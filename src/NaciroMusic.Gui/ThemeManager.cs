using System;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using NaciroMusic.Core;

namespace NaciroMusic.Gui;

/// <summary>
/// 外观主题管理：三态（跟随系统 / 浅色 / 深色）。
/// - 偏好存 gui.json 的 "theme"（system / light / dark），缺省 = system。
/// - system 模式读注册表 AppsUseLightTheme，并监听其变化实时跟随。
/// </summary>
public sealed class ThemeManager : IDisposable
{
    private const string RegPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string RegValue = "AppsUseLightTheme";

    private readonly App _app;
    private bool _disposed;
    private bool _systemCache;

    public Theme.ThemeMode Mode { get; private set; } = Theme.ThemeMode.System;

    public ThemeManager(App app)
    {
        _app = app;
    }

    /// <summary>启动时初始化：读偏好 + 首次 Apply + 挂注册表监听。</summary>
    public void Initialize()
    {
        Mode = ReadPreference();
        ApplyCurrent(notify: false);

        // 监听系统主题变化（仅在注册表值真的变了才触发，避免无关写触发）
        try
        {
            var key = Registry.CurrentUser.OpenSubKey(RegPath);
            if (key != null)
            {
                _systemCache = SystemDark(key);
                RegistryMonitor.Watch(RegPath, RegValue, OnSystemChanged);
            }
        }
        catch { }
    }

    private void OnSystemChanged(bool dark)
    {
        if (_disposed) return;
        _systemCache = dark;
        if (Mode == Theme.ThemeMode.System)
            ApplyCurrent(notify: true);
    }

    /// <summary>用户手动选择（设置窗口里）。</summary>
    public void Select(Theme.ThemeMode mode)
    {
        Mode = mode;
        Store.Save(("theme", ModeKey(mode)));
        ApplyCurrent(notify: true);
    }

    private void ApplyCurrent(bool notify)
    {
        var dark = Mode switch
        {
            Theme.ThemeMode.Dark => true,
            Theme.ThemeMode.Light => false,
            _ => SystemDarkCurrent()
        };
        Theme.Apply(Mode, dark);
        if (notify) _app.Window?.ApplyTheme();
    }

    private bool SystemDarkCurrent()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegPath);
            return key?.GetValue(RegValue) is int v && v == 0;
        }
        catch { return false; }
    }

    private static bool SystemDark(RegistryKey key)
        => key.GetValue(RegValue) is int v && v == 0;

    private static Theme.ThemeMode ReadPreference()
    {
        var raw = Jsonx.Str(Store.Load(), "theme")?.ToLowerInvariant();
        return raw switch
        {
            "light" => Theme.ThemeMode.Light,
            "dark" => Theme.ThemeMode.Dark,
            _ => Theme.ThemeMode.System
        };
    }

    private static string ModeKey(Theme.ThemeMode mode) => mode switch
    {
        Theme.ThemeMode.Light => "light",
        Theme.ThemeMode.Dark => "dark",
        _ => "system"
    };

    public void Dispose()
    {
        _disposed = true;
        try { RegistryMonitor.Stop(RegPath, RegValue); } catch { }
    }
}

/// <summary>轻量注册表监听：轮询目标值，变化时回调（避免 P/Invoke RegNotifyChangeKeyValue 的线程挂起）。</summary>
public static class RegistryMonitor
{
    private static readonly System.Collections.Generic.Dictionary<string, (System.Timers.Timer timer, int last, Action<bool> cb)>
        Watchers = new();

    public static void Watch(string path, string value, Action<bool> callback)
    {
        var keyName = path + "|" + value;
        if (Watchers.ContainsKey(keyName)) return;
        int last = -1;
        var timer = new System.Timers.Timer(1500) { AutoReset = true };
        timer.Elapsed += (_, _) =>
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(path);
                var v = key?.GetValue(value) is int i ? i : -1;
                if (v != last)
                {
                    last = v;
                    var dark = v == 0;
                    System.Windows.Application.Current?.Dispatcher.InvokeAsync(() => callback(dark));
                }
            }
            catch { }
        };
        Watchers[keyName] = (timer, last, callback);
        timer.Start();
    }

    public static void Stop(string path, string value)
    {
        var keyName = path + "|" + value;
        if (Watchers.TryGetValue(keyName, out var w))
        {
            w.timer.Stop();
            w.timer.Dispose();
            Watchers.Remove(keyName);
        }
    }
}
