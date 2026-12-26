using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using NaciroMusic.Core;

namespace NaciroMusic.Gui;

/// <summary>后台任务 → UI 线程的桥：回调统一回到 Dispatcher，工作线程不碰控件。</summary>
public static class Runtime
{
    public static void Run<T>(Func<T> work, Action<T> onDone = null, Action<Exception> onError = null)
    {
        Task.Run(() =>
        {
            try
            {
                var result = work();
                Post(() => onDone?.Invoke(result));
            }
            catch (Exception exc) { Post(() => onError?.Invoke(exc)); }
        });
    }

    public static void Run(Action work, Action onDone = null, Action<Exception> onError = null)
        => Run<object>(() => { work(); return null; }, _ => onDone?.Invoke(), onError);

    public static void Post(Action action)
    {
        var app = Application.Current;
        if (app == null) return;
        app.Dispatcher.InvokeAsync(() =>
        {
            try { action(); }
            catch (Exception e) { LogException(e.ToString()); }
        });
    }

    public static void LogException(string text)
    {
        try
        {
            Directory.CreateDirectory(Config.AppDir);
            File.AppendAllText(Path.Combine(Config.AppDir, "gui-crash.log"),
                text.TrimEnd() + "\n\n", Encoding.UTF8);
        }
        catch { }
    }

    public static bool OpenPath(string path, bool select = false)
    {
        if (string.IsNullOrEmpty(path)) return false;
        try
        {
            if (Directory.Exists(path)) { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); return true; }
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select,", path }, UseShellExecute = true });
                return true;
            }
            return false;
        }
        catch { return false; }
    }

    public static bool OpenFolder(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        try { Directory.CreateDirectory(path); } catch { return false; }
        return OpenPath(path);
    }

    /// <summary>用 WPF 自带的文件夹选择框，避免引入 WinForms 造成的类型冲突。</summary>
    public static string PickFolder(string initial, string description)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            InitialDirectory = string.IsNullOrEmpty(initial) ? "" : initial,
            Title = description
        };
        var owner = Application.Current?.MainWindow;
        return dialog.ShowDialog(owner) == true ? dialog.FolderName : null;
    }
}
