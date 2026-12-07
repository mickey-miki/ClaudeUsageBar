using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace ClaudeUsageBar;

static class Program
{
    [STAThread]
    static void Main()
    {
        using var mutex = new Mutex(true, @"Local\ClaudeUsageBar", out var first);
        if (!first) return;
        ApplicationConfiguration.Initialize();
        Application.Run(new TrayContext(new OAuthUsageSource()));
    }
}

sealed class TrayContext : ApplicationContext
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunName = "ClaudeUsageBar";
    static readonly TimeSpan Interval = TimeSpan.FromMinutes(5), ManualGap = TimeSpan.FromSeconds(30),
        AfterCredentialChange = TimeSpan.FromSeconds(3), ClaudeCodeGap = TimeSpan.FromHours(1),
        ClaudeCodeTimeout = TimeSpan.FromSeconds(30);

    readonly IUsageSource source;
    readonly AppState state = AppState.Load();
    readonly WidgetForm widget;
    readonly NotifyIcon tray;
    readonly System.Windows.Forms.Timer timer = new() { Interval = 100 };
    readonly FileSystemWatcher? watcher;
    DateTimeOffset nextDue = DateTimeOffset.MinValue, lastTry = DateTimeOffset.MinValue,
        blockedUntil = DateTimeOffset.MinValue;
    bool busy, failed, claudeCodeRunning;
    DateTimeOffset lastClaudeCode = DateTimeOffset.MinValue;

    public TrayContext(IUsageSource source)
    {
        this.source = source;
        widget = new WidgetForm(state);

        var startup = new ToolStripMenuItem("Windows起動時に開始");
        startup.Click += (_, _) => SetStartup(!IsStartup());
        var viaClaudeCode = new ToolStripMenuItem("期限切れ時に Claude Code で更新");
        viaClaudeCode.Click += (_, _) =>
        {
            state.RefreshViaClaudeCode = !state.RefreshViaClaudeCode;
            state.Save();
        };
        var menu = new ContextMenuStrip();
        menu.Items.Add("表示/非表示", null, (_, _) => Toggle());
        menu.Items.Add("タスクバーに配置", null, (_, _) =>
        {
            widget.DockToTaskbar();
            widget.Show();
            state.Visible = true;
            state.Save();
        });
        var colors = new ToolStripMenuItem("色");
        foreach (var theme in Theme.All)
        {
            var item = new ToolStripMenuItem(theme.Name);
            item.Click += (_, _) =>
            {
                state.Theme = theme.Name;
                state.Save();
                widget.ApplyTheme();
                UpdateTray(failed);
            };
            colors.DropDownItems.Add(item);
        }
        menu.Items.Add(colors);
        menu.Items.Add("今すぐ更新", null, async (_, _) => await RefreshAsync());
        menu.Items.Add(viaClaudeCode);
        menu.Items.Add(startup);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("終了", null, (_, _) => ExitThread());
        menu.Opening += (_, _) =>
        {
            startup.Checked = IsStartup();
            viaClaudeCode.Checked = state.RefreshViaClaudeCode;
            foreach (ToolStripMenuItem item in colors.DropDownItems)
                item.Checked = item.Text == Theme.Find(state.Theme).Name;
        };
        widget.ContextMenuStrip = menu;

        tray = new NotifyIcon { ContextMenuStrip = menu };
        tray.MouseDoubleClick += (_, e) => { if (e.Button == MouseButtons.Left) Toggle(); };
        UpdateTray(false);
        tray.Visible = true;

        // 経過判定を実時刻で行い、スリープ復帰後もすぐ更新する。
        timer.Tick += async (_, _) =>
        {
            var now = DateTimeOffset.UtcNow;
            // 取り直しの予定が近いときだけ細かく確かめ、普段は15秒ごとにする。
            timer.Interval = nextDue - now < TimeSpan.FromSeconds(15) && nextDue > now ? 1000 : 15000;
            widget.Invalidate();
            if (now >= nextDue) await RefreshAsync();
        };
        timer.Start();
        if (state.Visible) widget.Show();
        watcher = WatchCredentials();
    }

    // Claude Code がトークンを更新したら、失敗中の表示を待たずに取り直す（中身は読まず、変更の通知だけを使う）。
    FileSystemWatcher? WatchCredentials()
    {
        try
        {
            var w = new FileSystemWatcher(OAuthUsageSource.CredentialsDirectory, OAuthUsageSource.CredentialsFile)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                SynchronizingObject = widget
            };
            FileSystemEventHandler onChange = (_, _) => CredentialsChanged();
            w.Changed += onChange;
            w.Created += onChange;
            w.Renamed += (_, _) => CredentialsChanged();
            w.EnableRaisingEvents = true;
            return w;
        }
        catch (Exception e) when (e is ArgumentException or IOException or PlatformNotSupportedException)
        {
            return null; // フォルダーが無いときなどは、通常の5分ごとの更新だけにする。
        }
    }

    void CredentialsChanged()
    {
        if (!failed) return;
        // 書き込みが続けて起きても1回にまとめ、手動更新と同じ30秒の間隔は守る。
        var soon = DateTimeOffset.UtcNow + AfterCredentialChange;
        var allowed = lastTry + ManualGap;
        var due = soon > allowed ? soon : allowed;
        if (due < nextDue) nextDue = due;
        timer.Interval = 1000;
    }

    async Task RefreshAsync()
    {
        var now = DateTimeOffset.UtcNow;
        if (busy || now < blockedUntil || now - lastTry < ManualGap) return;
        busy = true;
        lastTry = now;
        nextDue = now + Interval;
        try
        {
            state.Last = await source.FetchAsync();
            state.Save();
            widget.SetStatus(false, null);
            UpdateTray(false);
        }
        catch (Exception e)
        {
            var known = e as UsageException;
            if (known?.RetryAfter is { } wait) nextDue = blockedUntil = DateTimeOffset.UtcNow + wait;
            var reason = known?.Message ?? "内部エラー";
            if (reason == "トークン期限切れ") reason += "（Claude Code を起動すると直ります）";
            widget.SetStatus(true, reason);
            if (known?.TokenExpired == true) RefreshViaClaudeCode();
            UpdateTray(true);
        }
        finally { busy = false; }
    }

    // 設定でオンのときだけ、Claude Code 自身にトークンを更新させる（このアプリはトークンを更新しない）。
    // 認証ファイルが書き換われば、WatchCredentials の見張りで取り直す。
    void RefreshViaClaudeCode()
    {
        var now = DateTimeOffset.UtcNow;
        if (!state.RefreshViaClaudeCode || claudeCodeRunning || now - lastClaudeCode < ClaudeCodeGap) return;
        var exe = FindClaudeCode();
        if (exe is null) return;
        lastClaudeCode = now;
        claudeCodeRunning = true;
        Task.Run(() =>
        {
            try
            {
                var info = new ProcessStartInfo(exe)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = Path.GetDirectoryName(exe)!
                };
                // auth status ではトークンが更新されない。mcp list は更新される（2026-12-08 確認）。
                info.ArgumentList.Add("mcp");
                info.ArgumentList.Add("list");
                using var p = Process.Start(info);
                if (p is null) return;
                p.StandardInput.Close();
                // 出力（アカウント情報を含みうる）は読まずに捨てる。
                p.OutputDataReceived += (_, _) => { };
                p.ErrorDataReceived += (_, _) => { };
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                if (!p.WaitForExit(ClaudeCodeTimeout)) p.Kill(true);
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException
                                          or IOException or NotSupportedException) { }
            finally { claudeCodeRunning = false; }
        });
    }

    /// <summary>PATH と既定のインストール先から、絶対パスの claude.exe を探す。</summary>
    static string? FindClaudeCode()
    {
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"));
        foreach (var dir in dirs)
        {
            try
            {
                if (!Path.IsPathFullyQualified(dir)) continue;
                var path = Path.Combine(dir, "claude.exe");
                if (File.Exists(path)) return path;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    void Toggle()
    {
        if (widget.Visible) widget.Hide();
        else { widget.Restore(); widget.Show(); }
        state.Visible = widget.Visible;
        state.Save();
    }

    static string StartupCommand => $"\"{Environment.ProcessPath}\"";

    static bool IsStartup()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return string.Equals(key?.GetValue(RunName) as string, StartupCommand, StringComparison.OrdinalIgnoreCase);
    }

    static void SetStartup(bool on)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (on) key.SetValue(RunName, StartupCommand);
            else key.DeleteValue(RunName, false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            MessageBox.Show("自動起動の設定を変更できませんでした。", "ClaudeUsageBar");
        }
    }

    void UpdateTray(bool failed)
    {
        this.failed = failed;
        var last = state.Last;
        var max = last is null ? 0 : Math.Max(last.FiveHour.Percent, last.SevenDay.Percent);
        using var bmp = new Bitmap(16, 16);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(32, 33, 36));
            using var b = new SolidBrush(failed || last is null ? Color.Gray : WidgetForm.LevelColor(max, Theme.Find(state.Theme).Accent));
            var h = Math.Max(2, (int)Math.Round(14 * Math.Clamp(max, 0, 100) / 100));
            g.FillRectangle(b, 3, 15 - h, 10, h);
        }
        var handle = bmp.GetHicon();
        var old = tray.Icon;
        using (var temp = Icon.FromHandle(handle)) tray.Icon = new Icon(temp, temp.Size);
        old?.Dispose();
        DestroyIcon(handle);
        tray.Text = last is null ? "ClaudeUsageBar"
            : $"5時間 {WidgetForm.Rounded(last.FiveHour.Percent)}% / 7日 {WidgetForm.Rounded(last.SevenDay.Percent)}%"
              + (failed ? "（更新失敗）" : "");
    }

    protected override void ExitThreadCore()
    {
        timer.Dispose();
        watcher?.Dispose();
        tray.Visible = false;
        tray.Dispose();
        widget.Dispose();
        base.ExitThreadCore();
    }

    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr handle);
}
