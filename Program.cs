﻿﻿﻿using CommunityToolkit.WinUI.Notifications;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;
using System.ComponentModel;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Forms;
using Svg;

internal static class Program
{
    // Default listener settings; editable values are persisted in settings.json.
    private const string DefaultListenIp = "192.168.1.22";
    private const int DefaultListenPort = 12000;
    private const string DefaultToken = "GeuoActivityAgent-Test-2026";

    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "ActivityAgent";
    private const string NotificationAppUserModelId = "OpenAI.ActivityAgent.Desktop";
    private const int MaxStoredEvents = 20_000;
    private const int MaxLogMessageChars = 16 * 1024;
    private const int MaxLegacyLogEntries = 2_000;
    private const int MaxLegacyLogMessageChars = 4 * 1024;

    private static readonly string DataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ActivityAgent");
    private static readonly string LegacyLogPath = Path.Combine(DataDirectory, "agent.log");
    private static readonly string DatabasePath = Path.Combine(DataDirectory, "activity.db");
    private static readonly string CustomIconPath = Path.Combine(DataDirectory, "custom-icon.ico");
    private static readonly string SettingsPath = Path.Combine(DataDirectory, "settings.json");
    private static AgentSettings _settings = AgentSettings.CreateDefault();

    private static readonly JsonSerializerOptions SettingsJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly object IconLock = new();
    private static readonly List<Icon> RetainedIcons = new();
    private static readonly ConcurrentDictionary<Guid, ClientConnection> Clients = new();
    private static ActivitySnapshot? _current;

    [STAThread]
    public static async Task Main()
    {
        // Per-monitor V2: text is rendered at the real device DPI and stays sharp.
        // Must run before any window or handle is created.
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        // Seed text rasterization with the system DPI present at startup. Each
        // window re-seeds from its own HWND on load and on WM_DPICHANGED; this
        // initial value only covers fonts requested before the first window.
        UiTheme.FontDpi = UiNative.GetSystemDpi();

        using var singleInstance = new Mutex(true, @"Local\ActivityAgent", out var isFirstInstance);
        if (!isFirstInstance)
            return;

        try
        {
            ActivityDatabase.Initialize();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not initialize Activity Agent database: {ex}");
            UiDialog.Show($"无法初始化本地 SQLite 数据库：\n{DatabasePath}\n\n{ex.Message}",
                "Activity Agent", UiDialogIcon.Error);
            return;
        }

        // Windows 10/11 uses the registered app identity and Start-menu shortcut
        // to choose the icon shown in the native notification attribution header.
        try
        {
            Marshal.ThrowExceptionForHR(SetCurrentProcessExplicitAppUserModelID(NotificationAppUserModelId));
            EnsureNotificationShortcut();
        }
        catch (Exception ex)
        {
            // Keep the agent usable if Windows blocks shortcut registration. The
            // notification attempt below will log the specific failure as well.
            Log($"Could not register native notification identity: {ex}");
        }

        LoadSettings();

        var startupSettings = Volatile.Read(ref _settings);
        var listenIp = startupSettings.ListenLoopback ? "127.0.0.1" : GetPreferredLocalIPv4Address() ?? startupSettings.ListenIp;
        var listenPort = startupSettings.ListenPort;

        using var cts = new CancellationTokenSource();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://{listenIp}:{listenPort}/ws/");

        try
        {
            listener.Start();
        }
        catch (HttpListenerException ex)
        {
            Log($"Listener could not start at {listenIp}:{listenPort}: {ex}");
            var openSettings = UiDialog.Confirm(
                $"Activity Agent 暂时无法监听 {listenIp}:{listenPort}。\n\n可能原因：端口已被占用、Windows URL ACL 权限不允许当前用户监听，或 IP 地址不可用。\n\n点击“是”打开设置修改监听 IP/端口；点击“否”退出。若确认是 URL ACL 权限问题，也可以尝试右键程序并选择“以管理员身份运行”。\n\n错误详情已保存到本地 SQLite 数据库：\n{DatabasePath}\n\n{ex.Message}",
                "Activity Agent - 监听设置");
            if (openSettings)
                ShowSettingsEditor();
            return;
        }
        catch (Exception ex)
        {
            Log($"Listener startup failed: {ex}");
            ShowError(            $"程序启动失败，详细信息已保存到本地 SQLite 数据库：\n{DatabasePath}\n\n{ex.Message}");
            return;
        }

        Log($"Activity Agent listening at ws://{listenIp}:{listenPort}/ws/");
        Log("App metadata only: no window titles, executable paths, or app icons are sent.");

        var trayThread = new Thread(() => RunTray(() =>
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
        }))
        {
            IsBackground = true,
            Name = "Activity Agent tray"
        };
        trayThread.SetApartmentState(ApartmentState.STA);
        trayThread.Start();

        var pollTask = PollForegroundAsync(cts.Token);
        try
        {
            while (!cts.IsCancellationRequested && listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync().WaitAsync(cts.Token);
                }
                catch (OperationCanceledException) { break; }
                catch (HttpListenerException) when (cts.IsCancellationRequested) { break; }

                _ = Task.Run(() => HandleContextAsync(context, cts.Token));
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            cts.Cancel();
            try { await pollTask; } catch (OperationCanceledException) { }
            try { ActivityDatabase.CloseCurrentSession(DateTimeOffset.UtcNow); }
            catch (Exception ex) { Log($"Could not close the active app session: {ex}"); }
            if (trayThread.IsAlive)
                trayThread.Join(1500);
            lock (IconLock)
            {
                foreach (var icon in RetainedIcons)
                    icon.Dispose();
                RetainedIcons.Clear();
            }
        }
    }

    private static void RunTray(Action requestExit)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        using var trayIcon = new NotifyIcon { Text = "Activity Agent" };
        try
        {
            ApplyTrayIcon(trayIcon);
        }
        catch (Exception ex)
        {
            Log($"Could not initialize tray icon: {ex}");
            UiDialog.Show(ex.Message, "Activity Agent", UiDialogIcon.Error);
            requestExit();
            return;
        }
        trayIcon.Visible = true;
        trayIcon.BalloonTipTitle = "Activity Agent";
        trayIcon.BalloonTipText = "正在后台检测当前打开的软件。";
        trayIcon.BalloonTipIcon = ToolTipIcon.Info;
        TrayPopupForm? activeMenu = null;

        trayIcon.MouseUp += (_, e) =>
        {
            if (e.Button != MouseButtons.Left && e.Button != MouseButtons.Right)
                return;

            if (activeMenu is { IsDisposed: false, Visible: true })
            {
                activeMenu.CloseAnimated();
                return;
            }

            if (activeMenu is { IsDisposed: false })
                return;

            var menu = new TrayPopupForm(new List<TrayPopupEntry>
            {
                TrayPopupEntry.Header("Activity Agent"),
                TrayPopupEntry.Separator(),
                new("开机时自动启动", MenuIcons.Power, () =>
                {
                    var enable = !IsStartupEnabled();
                    try
                    {
                        SetStartupEnabled(enable);
                        trayIconSafeNotify("Activity Agent", enable ? "已添加到开机启动项" : "已关闭开机自动启动");
                        Log(enable ? "Startup enabled by user." : "Startup disabled by user.");
                    }
                    catch (Exception ex)
                    {
                        Log($"Could not change startup setting: {ex}");
                        UiDialog.Show($"修改开机启动设置失败：\n{ex.Message}", "Activity Agent", UiDialogIcon.Error);
                    }
                }, IsChecked: IsStartupEnabled()),
                new("映射排除与设置…", MenuIcons.Settings, () => ShowSettingsEditor()),
                new("更换托盘图标…", MenuIcons.Image, ChooseCustomIcon),
                new("恢复默认图标", MenuIcons.Refresh, ResetCustomIcon),
                TrayPopupEntry.Separator(),
                new("查看运行日志", MenuIcons.List, () => ShowSettingsEditor(openLogs: true)),
                TrayPopupEntry.Separator(),
                new("退出 Activity Agent", MenuIcons.Logout, () =>
                {
                    requestExit();
                    Application.ExitThread();
                }, IsDanger: true)
            });
            activeMenu = menu;
            menu.FormClosed += (_, _) =>
            {
                if (ReferenceEquals(activeMenu, menu))
                    activeMenu = null;
            };
            menu.ShowAtCursor();
        };

        // NotifyIcon requires a Windows message loop.
        Application.Run();
        trayIcon.Visible = false;
        _trayIconForNotifications = null;
    }

    // Tray handlers run on the STA tray thread. The currently displayed icon is kept alive
    // until shutdown so Explorer never sees a disposed HICON while the tray is refreshing.
    private static NotifyIcon? _trayIconForNotifications;


    private static void trayIconSafeNotify(string title, string message)
    {
        try
        {
            // CommunityToolkit.WinUI.Notifications provides the desktop-compatible
            // ToastContentBuilder.Show() API; no Windows.UI.* types are needed here.
            EnsureNotificationShortcut();
            new ToastContentBuilder()
                .AddText(string.IsNullOrWhiteSpace(title) ? "Activity Agent" : title)
                .AddText(message ?? string.Empty)
                .Show();
        }
        catch (Exception ex)
        {
            Log($"Could not show native Windows notification: {ex}");
        }
    }

    private static void EnsureNotificationShortcut()
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            throw new InvalidOperationException("无法确定 ActivityAgent.exe 的有效路径。");

        var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        var shortcutPath = Path.Combine(programs, "Activity Agent.lnk");
        Directory.CreateDirectory(Path.GetDirectoryName(shortcutPath)!);

        // Create/update a per-user Start-menu shortcut with the EXE icon.
        var shellType = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("无法创建 Windows 开始菜单快捷方式（WScript.Shell 不可用）。");
        dynamic shell = Activator.CreateInstance(shellType)!;
        try
        {
            dynamic shortcut = shell.CreateShortcut(shortcutPath);
            try
            {
                shortcut.TargetPath = exePath;
                shortcut.WorkingDirectory = Path.GetDirectoryName(exePath)!;
                shortcut.IconLocation = $"{exePath},0";
                shortcut.Description = "Activity Agent";
                shortcut.Save();
            }
            finally
            {
                if (Marshal.IsComObject(shortcut)) Marshal.FinalReleaseComObject(shortcut);
            }
        }
        finally
        {
            if (Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell);
        }

        // Assign System.AppUserModel.ID to the .lnk. This is the identity Windows
        // requires for desktop toast notifications from unpackaged Win32 apps.
        var iid = typeof(IPropertyStore).GUID;
        var hr = SHGetPropertyStoreFromParsingName(shortcutPath, IntPtr.Zero, 2, ref iid, out var store);
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            var key = new PropertyKey
            {
                FormatId = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"),
                PropertyId = 5 // PKEY_AppUserModel_ID
            };
            var value = PropVariant.FromString(NotificationAppUserModelId);
            try
            {
                Marshal.ThrowExceptionForHR(store.SetValue(ref key, ref value));
                Marshal.ThrowExceptionForHR(store.Commit());
            }
            finally
            {
                PropVariantClear(ref value);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(store);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appID);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHGetPropertyStoreFromParsingName(
        string path, IntPtr bindContext, uint flags, ref Guid riid, out IPropertyStore propertyStore);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant propVariant);

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint propertyCount);
        [PreserveSig] int GetAt(uint propertyIndex, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public uint PropertyId;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort VariantType;
        [FieldOffset(8)] public IntPtr PointerValue;

        public static PropVariant FromString(string value) => new()
        {
            VariantType = 31, // VT_LPWSTR
            PointerValue = Marshal.StringToCoTaskMemUni(value)
        };
    }

    private static void ApplyTrayIcon(NotifyIcon trayIcon)
    {
        var icon = LoadTrayIcon();
        lock (IconLock)
            RetainedIcons.Add(icon);
        trayIcon.Icon = icon;
        _trayIconForNotifications = trayIcon;
    }

    private static Icon LoadTrayIcon()
    {
        if (File.Exists(CustomIconPath))
        {
            try { return new Icon(CustomIconPath); }
            catch (Exception ex) { Log($"Could not load custom tray icon: {ex.Message}"); }
        }

        // The build embeds app.ico as the EXE's native application icon.
        // Extract that icon for the tray as well, so the published EXE has no
        // runtime dependency on a separate app.ico file beside it.
        return LoadExecutableIcon();
    }

    // Always use the icon embedded in this EXE for ordinary application windows,
    // independent of any user-selected custom tray icon.
    private static Icon? _appIcon;

    /// <summary>The EXE's own icon, loaded once and shared by every window.</summary>
    private static Icon AppIcon => _appIcon ??= LoadExecutableIcon();

    private static Icon LoadExecutableIcon()
    {
        var executablePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executablePath))
            throw new InvalidOperationException("无法确定程序 EXE 路径，不能读取内置默认图标。");

        try
        {
            var icon = Icon.ExtractAssociatedIcon(executablePath);
            if (icon is null)
                throw new InvalidDataException($"无法从 EXE 中提取默认图标：{executablePath}");

            Log($"Loaded embedded executable icon: {executablePath}");
            return icon;
        }
        catch (Exception ex)
        {
            Log($"Could not extract icon from executable '{executablePath}': {ex}");
            throw new InvalidDataException($"无法读取 EXE 内置图标：{executablePath}。请确认打包时已使用 app.ico 设置 ApplicationIcon。", ex);
        }
    }

    private static void ChooseCustomIcon()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "选择托盘图标",
            Filter = "图标或图片|*.ico;*.png;*.jpg;*.jpeg;*.bmp|ICO 图标|*.ico|PNG 图片|*.png|JPEG 图片|*.jpg;*.jpeg|BMP 图片|*.bmp",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog() != DialogResult.OK)
            return;

        var tempPath = CustomIconPath + ".tmp";
        try
        {
            Directory.CreateDirectory(DataDirectory);
            var extension = Path.GetExtension(dialog.FileName);
            using Icon icon = extension.Equals(".ico", StringComparison.OrdinalIgnoreCase)
                ? new Icon(dialog.FileName)
                : CreateIconFromImage(dialog.FileName);
            using (var stream = File.Create(tempPath))
                icon.Save(stream);
            File.Move(tempPath, CustomIconPath, true);

            if (_trayIconForNotifications is not null)
                ApplyTrayIcon(_trayIconForNotifications);
            trayIconSafeNotify("Activity Agent", "托盘图标已更新");
            Log($"Custom tray icon changed from: {dialog.FileName}");
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            Log($"Could not change tray icon: {ex}");
            UiDialog.Show($"无法使用这张图片作为托盘图标：\n{ex.Message}", "Activity Agent", UiDialogIcon.Error);
        }
    }

    private static Icon CreateIconFromImage(string imagePath)
    {
        using var source = Image.FromFile(imagePath);
        using var bitmap = new Bitmap(64, 64, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.Transparent);
            graphics.CompositingQuality = CompositingQuality.HighQuality;
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.SmoothingMode = SmoothingMode.HighQuality;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;

            var scale = Math.Min(64f / source.Width, 64f / source.Height);
            var width = Math.Max(1, (int)Math.Round(source.Width * scale));
            var height = Math.Max(1, (int)Math.Round(source.Height * scale));
            var destination = new Rectangle((64 - width) / 2, (64 - height) / 2, width, height);
            graphics.DrawImage(source, destination);
        }

        var handle = bitmap.GetHicon();
        try
        {
            var icon = Icon.FromHandle(handle);
            return (Icon)icon.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(nint hIcon);

    private static void ResetCustomIcon()
    {
        try
        {
            if (File.Exists(CustomIconPath))
                File.Delete(CustomIconPath);
            if (_trayIconForNotifications is not null)
                ApplyTrayIcon(_trayIconForNotifications);
            trayIconSafeNotify("Activity Agent", "已恢复默认托盘图标");
            Log("Custom tray icon reset.");
        }
        catch (Exception ex)
        {
            Log($"Could not reset tray icon: {ex}");
            UiDialog.Show($"恢复默认图标失败：\n{ex.Message}", "Activity Agent", UiDialogIcon.Error);
        }
    }

    private static bool IsStartupEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
            return key?.GetValue(StartupValueName) is string command && !string.IsNullOrWhiteSpace(command);
        }
        catch (Exception ex)
        {
            Log($"Could not read startup setting: {ex.Message}");
            return false;
        }
    }

    private static void SetStartupEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, true)
            ?? throw new InvalidOperationException("无法打开当前用户的开机启动注册表项。");

        if (enabled)
        {
            var executablePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executablePath))
                throw new InvalidOperationException("无法确定程序 EXE 路径。");
            key.SetValue(StartupValueName, $"\"{executablePath}\"");
        }
        else
        {
            key.DeleteValue(StartupValueName, false);
        }
    }

    private static void ShowError(string message)
    {
        Log(message);
        UiDialog.Show(message, "Activity Agent", UiDialogIcon.Error);
    }

    private static void RestartApplication()
    {
        try
        {
            var executablePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executablePath))
                throw new InvalidOperationException("无法确定当前程序路径。");

            // Delay the relaunch until this process exits and releases its single-instance mutex.
            var startInfo = new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add($"timeout /t 2 /nobreak >nul & start \"\" \"{executablePath}\"");
            Process.Start(startInfo);
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            Log($"Automatic restart failed: {ex}");
            UiDialog.Show(
                $"设置已保存，但程序自动重启失败。请手动重新打开 Activity Agent。\n\n{ex.Message}",
                "Activity Agent", UiDialogIcon.Warning);
        }
    }

    private static async Task HandleContextAsync(HttpListenerContext context, CancellationToken ct)
    {
        Guid? registeredClientId = null;
        try
        {
            var path = context.Request.Url?.AbsolutePath;
            var settings = Volatile.Read(ref _settings);
            if (!IsAuthorizedRequest(context, settings))
            {
                context.Response.StatusCode = (int)HttpStatusCode.Unauthorized;
                context.Response.Close();
                Log("Rejected remote request: invalid token.");
                return;
            }

            if (path == "/ws/api/usage")
            {
                await HandleUsageApiAsync(context, ct);
                return;
            }

            if (!context.Request.IsWebSocketRequest || path != "/ws/")
            {
                context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                context.Response.Close();
                return;
            }

            var wsContext = await context.AcceptWebSocketAsync(subProtocol: null);
            using var ws = wsContext.WebSocket;
            var clientId = Guid.NewGuid();
            registeredClientId = clientId;
            var client = new ClientConnection(ws);
            Clients[clientId] = client;
            Log($"Client connected: {context.Request.RemoteEndPoint}");

            await SendJsonAsync(client, new
            {
                type = "start..",
                protocolVersion = 1,
                server = "ActivityAgent",
                current = GetCurrentSnapshot()
            }, ct);

            var buffer = new byte[8192];
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        if (ws.State == WebSocketState.Open)
                            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                        Log("Client disconnected.");
                        return;
                    }

                    if (result.MessageType != WebSocketMessageType.Text)
                    {
                        await ws.CloseAsync(WebSocketCloseStatus.InvalidMessageType, "text messages only", CancellationToken.None);
                        return;
                    }

                    message.Write(buffer, 0, result.Count);
                    if (message.Length > 64 * 1024)
                    {
                        await ws.CloseAsync(WebSocketCloseStatus.MessageTooBig, "message too large", CancellationToken.None);
                        return;
                    }
                } while (!result.EndOfMessage);

                await HandleClientMessageAsync(client, Encoding.UTF8.GetString(message.ToArray()), ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException ex) { Log($"WebSocket error: {ex.Message}"); }
        catch (HttpListenerException ex) { Log($"HTTP listener error: {ex.Message}"); }
        catch (Exception ex) { Log($"Client error: {ex}"); }
        finally
        {
            if (registeredClientId is Guid id)
                Clients.TryRemove(id, out _);
        }
    }

    private static bool IsAuthorizedRequest(HttpListenerContext context, AgentSettings settings)
    {
        var isLoopback = context.Request.RemoteEndPoint is not null &&
                         IPAddress.IsLoopback(context.Request.RemoteEndPoint.Address);
        if (isLoopback || !settings.RequireToken)
            return true;

        var authorization = context.Request.Headers["Authorization"];
        var suppliedToken = authorization is not null &&
                            authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? authorization["Bearer ".Length..].Trim()
            : null;
        return FixedTimeEquals(suppliedToken, settings.Token);
    }

    private static async Task HandleUsageApiAsync(HttpListenerContext context, CancellationToken ct)
    {
        if (!string.Equals(context.Request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = (int)HttpStatusCode.MethodNotAllowed;
            context.Response.Headers[HttpResponseHeader.Allow] = "GET";
            context.Response.Close();
            return;
        }

        DateTimeOffset? from = null;
        DateTimeOffset? to = null;
        var fromText = context.Request.QueryString["from"];
        var toText = context.Request.QueryString["to"];
        if ((fromText is null) != (toText is null))
        {
            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
            var error = Encoding.UTF8.GetBytes("Both 'from' and 'to' query parameters are required.");
            context.Response.ContentLength64 = error.Length;
            await context.Response.OutputStream.WriteAsync(error, ct);
            context.Response.Close();
            return;
        }
        if (fromText is not null)
        {
            if (!DateTimeOffset.TryParse(fromText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedFrom) ||
                !DateTimeOffset.TryParse(toText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedTo) ||
                parsedFrom >= parsedTo)
            {
                context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                var error = Encoding.UTF8.GetBytes("'from' and 'to' must be valid ISO 8601 timestamps with from < to.");
                context.Response.ContentLength64 = error.Length;
                await context.Response.OutputStream.WriteAsync(error, ct);
                context.Response.Close();
                return;
            }
            from = parsedFrom;
            to = parsedTo;
        }

        var items = ActivityDatabase.GetAppUsage(from, to, "duration", descending: true);
        var response = new AppUsageApiResponse(from, to, items.Select(x =>
            new AppUsageApiItem(x.Category, x.AppName, x.Count, x.DurationSeconds)).ToList());
        var payload = JsonSerializer.Serialize(response, JsonOptions);
        context.Response.StatusCode = (int)HttpStatusCode.OK;
        context.Response.ContentType = "application/json; charset=utf-8";
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        context.Response.ContentLength64 = payloadBytes.Length;
        await context.Response.OutputStream.WriteAsync(payloadBytes, ct);
        context.Response.Close();
    }

    private static async Task HandleClientMessageAsync(ClientConnection client, string text, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var typeEl) ? typeEl.GetString() : null;

            switch (type)
            {
                case "get_current":
                    await SendJsonAsync(client, new { type = "current", current = GetCurrentSnapshot() }, ct);
                    break;
                case "ping":
                    await SendJsonAsync(client, new { type = "pong", timestamp = DateTimeOffset.UtcNow }, ct);
                    break;
                default:
                    await SendJsonAsync(client, new
                    {
                        type = "error",
                        message = "Unknown message type. Supported: get_current, ping."
                    }, ct);
                    break;
            }
        }
        catch (JsonException)
        {
            await SendJsonAsync(client, new { type = "error", message = "Invalid JSON." }, ct);
        }
    }

    private static async Task PollForegroundAsync(CancellationToken ct)
    {
        var nextHeartbeat = DateTimeOffset.UtcNow.AddSeconds(10);
        var sessionOpen = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var next = ForegroundAppReader.Read(out var pauseSession);
                if (next is not null && (_current?.AppId != next.AppId || _current?.Name != next.Name))
                {
                    _current = next with { ChangedAt = DateTimeOffset.UtcNow };
                    ActivityDatabase.RecordActivity(_current);
                    sessionOpen = true;
                    await BroadcastAsync(new { type = "activity", current = _current }, ct);
                }
                else if (next is not null && !sessionOpen)
                {
                    ActivityDatabase.StartSession(next);
                    sessionOpen = true;
                }
                else if (pauseSession && sessionOpen)
                {
                    ActivityDatabase.CloseCurrentSession(DateTimeOffset.UtcNow);
                    sessionOpen = false;
                }

                var now = DateTimeOffset.UtcNow;
                if (now >= nextHeartbeat)
                {
                    if (sessionOpen)
                        ActivityDatabase.TouchCurrentSession(now);
                    nextHeartbeat = now.AddSeconds(10);
                }
                await Task.Delay(500, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log($"Foreground detection error: {ex.Message}");
                await Task.Delay(500, ct);
            }
        }
    }

    private static ActivitySnapshot? GetCurrentSnapshot() => _current;

    private static async Task BroadcastAsync(object value, CancellationToken ct)
    {
        foreach (var pair in Clients)
        {
            try
            {
                await SendJsonAsync(pair.Value, value, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log($"Broadcast failed for client {pair.Key}: {ex.Message}");
                Clients.TryRemove(pair.Key, out _);
            }
        }
    }

    private static async Task SendJsonAsync(ClientConnection client, object value, CancellationToken ct)
    {
        var ws = client.Socket;
        if (ws.State != WebSocketState.Open) return;

        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, JsonOptions));
        await client.SendLock.WaitAsync(ct);
        try
        {
            if (ws.State == WebSocketState.Open)
                await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
        }
        finally
        {
            client.SendLock.Release();
        }
    }

    private sealed class ClientConnection(WebSocket socket)
    {
        public WebSocket Socket { get; } = socket;
        public SemaphoreSlim SendLock { get; } = new(1, 1);
    }

    private static bool FixedTimeEquals(string? a, string b)
    {
        if (a is null) return false;
        var ba = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return ba.Length == bb.Length &&
               System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(ba, bb);
    }

    private static void Log(string message)
    {
        try
        {
            ActivityDatabase.AddLog(message);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not write Activity Agent log to SQLite: {ex}");
        }
    }

    internal sealed record ActivitySnapshot(
        string AppId,
        string Name,
        DateTimeOffset ChangedAt,
        [property: JsonIgnore] string Category = "未分类");

    private sealed record ActivityLogRow(string Time, string Type, string Category, string AppName, string Message);
    private sealed record AppUsageSummary(string Category, string AppName, long Count, long DurationSeconds);
    private sealed record AppUsageApiItem(string Category, string AppName, long Count, long DurationSeconds);
    private sealed record AppUsageApiResponse(DateTimeOffset? From, DateTimeOffset? To, List<AppUsageApiItem> Items);

    private static class ActivityDatabase
    {
        private static readonly object Sync = new();
        private static int _writesUntilCleanup;
        private static long _storedEventCount;

        private static SqliteConnection OpenConnection()
        {
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = DatabasePath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false,
                DefaultTimeout = 5
            }.ToString());
            try
            {
                connection.Open();
                using var timeout = connection.CreateCommand();
                timeout.CommandText = "PRAGMA busy_timeout = 5000;";
                timeout.ExecuteNonQuery();
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        public static void Initialize()
        {
            lock (Sync)
            {
                Directory.CreateDirectory(DataDirectory);
                using var connection = OpenConnection();
                using (var schema = connection.CreateCommand())
                {
                    schema.CommandText = """
                        CREATE TABLE IF NOT EXISTS Events (
                            Id INTEGER PRIMARY KEY AUTOINCREMENT,
                            Timestamp TEXT NOT NULL,
                            Kind TEXT NOT NULL,
                            Message TEXT NOT NULL,
                            AppId TEXT NOT NULL DEFAULT '',
                            AppName TEXT NOT NULL DEFAULT '',
                            Category TEXT NOT NULL DEFAULT ''
                        );
                        CREATE INDEX IF NOT EXISTS IX_Events_Timestamp ON Events(Timestamp DESC);
                        CREATE INDEX IF NOT EXISTS IX_Events_Kind_AppId ON Events(Kind, AppId);
                        CREATE TABLE IF NOT EXISTS AppSessions (
                            Id INTEGER PRIMARY KEY AUTOINCREMENT,
                            AppId TEXT NOT NULL,
                            AppName TEXT NOT NULL,
                            Category TEXT NOT NULL,
                            StartedAt TEXT NOT NULL,
                            LastSeenAt TEXT NOT NULL,
                            EndedAt TEXT NULL
                        );
                        CREATE INDEX IF NOT EXISTS IX_AppSessions_Range ON AppSessions(StartedAt, EndedAt);
                        CREATE TABLE IF NOT EXISTS Metadata (Key TEXT PRIMARY KEY, Value TEXT NOT NULL);
                        """;
                    schema.ExecuteNonQuery();
                }

                using (var closeStaleSessions = connection.CreateCommand())
                {
                    closeStaleSessions.CommandText = """
                        UPDATE AppSessions
                        SET EndedAt = CASE WHEN LastSeenAt < StartedAt THEN StartedAt ELSE LastSeenAt END
                        WHERE EndedAt IS NULL;
                        """;
                    closeStaleSessions.ExecuteNonQuery();
                }

                try
                {
                    ImportLegacyLog(connection);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Could not migrate legacy Activity Agent log: {ex}");
                }
                Cleanup(connection);
                _storedEventCount = GetEventCount(connection);
            }
        }

        private static void ImportLegacyLog(SqliteConnection connection)
        {
            using var check = connection.CreateCommand();
            check.CommandText = "SELECT Value FROM Metadata WHERE Key = 'LegacyLogImported';";
            if (string.Equals(check.ExecuteScalar() as string, "1", StringComparison.Ordinal))
            {
                TryDeleteLegacyLog();
                return;
            }

            var lines = new Queue<string>();
            if (File.Exists(LegacyLogPath))
            {
                using var stream = new FileStream(LegacyLogPath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8, true);
                while (reader.ReadLine() is { } line)
                {
                    if (line.Length > MaxLegacyLogMessageChars)
                        line = line[..MaxLegacyLogMessageChars] + " [truncated]";
                    if (lines.Count == MaxLegacyLogEntries)
                        lines.Dequeue();
                    lines.Enqueue(line);
                }
            }

            using var transaction = connection.BeginTransaction();
            foreach (var line in lines)
            {
                var timestamp = DateTimeOffset.Now;
                var message = line;
                if (line.Length > 22 && line[0] == '[' && line[20] == ']' &&
                    DateTimeOffset.TryParseExact(line.AsSpan(1, 19), "yyyy-MM-dd HH:mm:ss",
                        CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed))
                {
                    timestamp = parsed;
                    message = line[22..];
                }
                Insert(connection, transaction, "log", timestamp, message, "", "", "");
            }

            using (var mark = connection.CreateCommand())
            {
                mark.Transaction = transaction;
                mark.CommandText = "INSERT OR REPLACE INTO Metadata(Key, Value) VALUES('LegacyLogImported', '1');";
                mark.ExecuteNonQuery();
            }
            transaction.Commit();
            TryDeleteLegacyLog();
        }

        private static void TryDeleteLegacyLog()
        {
            try
            {
                if (File.Exists(LegacyLogPath))
                    File.Delete(LegacyLogPath);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Could not remove migrated legacy log {LegacyLogPath}: {ex}");
            }
        }

        public static void AddLog(string message) =>
            Add("log", DateTimeOffset.UtcNow, message, "", "", "");

        public static void RecordActivity(ActivitySnapshot activity)
        {
            lock (Sync)
            {
                using var connection = OpenConnection();
                using var transaction = connection.BeginTransaction();
                var timestamp = activity.ChangedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
                using (var closePrevious = connection.CreateCommand())
                {
                    closePrevious.Transaction = transaction;
                    closePrevious.CommandText = """
                        UPDATE AppSessions SET EndedAt = $timestamp, LastSeenAt = $timestamp
                        WHERE EndedAt IS NULL;
                        """;
                    closePrevious.Parameters.AddWithValue("$timestamp", timestamp);
                    closePrevious.ExecuteNonQuery();
                }

                InsertSession(connection, transaction, activity, timestamp);

                Insert(connection, transaction, "activity", activity.ChangedAt,
                    $"Foreground app: {activity.Name} ({activity.AppId})",
                    activity.AppId, activity.Name, activity.Category);
                transaction.Commit();
                _storedEventCount++;
                if (_storedEventCount > MaxStoredEvents || ++_writesUntilCleanup >= 100)
                {
                    Cleanup(connection);
                    _writesUntilCleanup = 0;
                    _storedEventCount = GetEventCount(connection);
                }
            }
        }

        public static void StartSession(ActivitySnapshot activity)
        {
            lock (Sync)
            {
                using var connection = OpenConnection();
                using var transaction = connection.BeginTransaction();
                var timestamp = activity.ChangedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
                using (var closePrevious = connection.CreateCommand())
                {
                    closePrevious.Transaction = transaction;
                    closePrevious.CommandText = """
                        UPDATE AppSessions SET EndedAt = $timestamp, LastSeenAt = $timestamp
                        WHERE EndedAt IS NULL;
                        """;
                    closePrevious.Parameters.AddWithValue("$timestamp", timestamp);
                    closePrevious.ExecuteNonQuery();
                }
                InsertSession(connection, transaction, activity, timestamp);
                transaction.Commit();
            }
        }

        private static void InsertSession(SqliteConnection connection, SqliteTransaction transaction,
            ActivitySnapshot activity, string timestamp)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO AppSessions(AppId, AppName, Category, StartedAt, LastSeenAt)
                VALUES($appId, $appName, $category, $timestamp, $timestamp);
                """;
            command.Parameters.AddWithValue("$appId", activity.AppId);
            command.Parameters.AddWithValue("$appName", activity.Name);
            command.Parameters.AddWithValue("$category", activity.Category);
            command.Parameters.AddWithValue("$timestamp", timestamp);
            command.ExecuteNonQuery();
        }

        public static void TouchCurrentSession(DateTimeOffset timestamp)
        {
            lock (Sync)
            {
                using var connection = OpenConnection();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    UPDATE AppSessions SET LastSeenAt = $timestamp
                    WHERE EndedAt IS NULL;
                    """;
                command.Parameters.AddWithValue("$timestamp", timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                command.ExecuteNonQuery();
            }
        }

        public static void CloseCurrentSession(DateTimeOffset timestamp)
        {
            lock (Sync)
            {
                using var connection = OpenConnection();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    UPDATE AppSessions SET EndedAt = $timestamp, LastSeenAt = $timestamp
                    WHERE EndedAt IS NULL;
                    """;
                command.Parameters.AddWithValue("$timestamp", timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                command.ExecuteNonQuery();
            }
        }

        private static void Add(string kind, DateTimeOffset timestamp, string message,
            string appId, string appName, string category)
        {
            lock (Sync)
            {
                using var connection = OpenConnection();
                Insert(connection, null, kind, timestamp, message, appId, appName, category);
                _storedEventCount++;
                if (_storedEventCount > MaxStoredEvents || ++_writesUntilCleanup >= 100)
                {
                    Cleanup(connection);
                    _writesUntilCleanup = 0;
                    _storedEventCount = GetEventCount(connection);
                }
            }
        }

        private static void Insert(SqliteConnection connection, SqliteTransaction? transaction,
            string kind, DateTimeOffset timestamp, string message, string appId, string appName, string category)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO Events(Timestamp, Kind, Message, AppId, AppName, Category)
                VALUES($timestamp, $kind, $message, $appId, $appName, $category);
                """;
            command.Parameters.AddWithValue("$timestamp", timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$kind", kind);
            command.Parameters.AddWithValue("$message", message.Length <= MaxLogMessageChars
                ? message
                : message[..MaxLogMessageChars] + " [truncated]");
            command.Parameters.AddWithValue("$appId", appId);
            command.Parameters.AddWithValue("$appName", appName);
            command.Parameters.AddWithValue("$category", category);
            command.ExecuteNonQuery();
        }

        private static void Cleanup(SqliteConnection connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                DELETE FROM Events
                WHERE Timestamp < $cutoff
                   OR Id NOT IN (SELECT Id FROM Events ORDER BY Id DESC LIMIT $maxRows);
                DELETE FROM AppSessions
                WHERE COALESCE(EndedAt, LastSeenAt, StartedAt) < $cutoff
                   OR Id NOT IN (SELECT Id FROM AppSessions ORDER BY Id DESC LIMIT $maxRows);
                """;
            command.Parameters.AddWithValue("$cutoff", DateTimeOffset.UtcNow.AddDays(-90).ToString("O", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$maxRows", MaxStoredEvents);
            command.ExecuteNonQuery();
        }

        private static long GetEventCount(SqliteConnection connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM Events;";
            return (long)(command.ExecuteScalar() ?? 0L);
        }

        public static List<ActivityLogRow> GetRecentEvents()
        {
            lock (Sync)
            {
                using var connection = OpenConnection();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    SELECT Timestamp, Kind, Category, AppName, Message
                    FROM Events ORDER BY Id DESC LIMIT 500;
                    """;
                using var reader = command.ExecuteReader();
                var rows = new List<ActivityLogRow>();
                while (reader.Read())
                {
                    var timestamp = DateTimeOffset.Parse(reader.GetString(0), CultureInfo.InvariantCulture).ToLocalTime();
                    var kind = reader.GetString(1);
                    rows.Add(new ActivityLogRow(timestamp.ToString("yyyy-MM-dd HH:mm:ss"), kind == "activity" ? "应用切换" : "日志",
                        reader.GetString(2), reader.GetString(3), reader.GetString(4)));
                }
                return rows;
            }
        }

        public static List<AppUsageSummary> GetAppUsage(DateTimeOffset? from = null, DateTimeOffset? to = null,
            string sortBy = "count", bool descending = true)
        {
            lock (Sync)
            {
                using var connection = OpenConnection();
                var now = DateTimeOffset.UtcNow;
                var rangeStart = from?.ToUniversalTime() ?? DateTimeOffset.MinValue;
                var rangeEnd = (to?.ToUniversalTime() ?? now) < now ? to!.Value.ToUniversalTime() : now;
                var startText = rangeStart.ToString("O", CultureInfo.InvariantCulture);
                var endText = rangeEnd.ToString("O", CultureInfo.InvariantCulture);
                var counts = new Dictionary<string, (string Category, string AppName, long Count)>(StringComparer.Ordinal);

                using (var command = connection.CreateCommand())
                {
                    command.CommandText = """
                        SELECT AppId, COUNT(*),
                            (SELECT Category FROM Events latest WHERE latest.Kind = 'activity'
                                AND latest.AppId = current.AppId AND latest.Timestamp >= $start AND latest.Timestamp < $end
                                ORDER BY latest.Id DESC LIMIT 1),
                            (SELECT AppName FROM Events latest WHERE latest.Kind = 'activity'
                                AND latest.AppId = current.AppId AND latest.Timestamp >= $start AND latest.Timestamp < $end
                                ORDER BY latest.Id DESC LIMIT 1)
                        FROM Events current
                        WHERE Kind = 'activity' AND Timestamp >= $start AND Timestamp < $end
                        GROUP BY AppId;
                        """;
                    command.Parameters.AddWithValue("$start", startText);
                    command.Parameters.AddWithValue("$end", endText);
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                        counts[reader.GetString(0)] = (
                            reader.IsDBNull(2) ? "" : reader.GetString(2),
                            reader.IsDBNull(3) ? "" : reader.GetString(3),
                            reader.GetInt64(1));
                }

                var durations = new Dictionary<string, long>(StringComparer.Ordinal);
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = """
                        SELECT AppId, AppName, Category, StartedAt, COALESCE(EndedAt, LastSeenAt)
                        FROM AppSessions
                        WHERE StartedAt < $end AND COALESCE(EndedAt, LastSeenAt) > $start;
                        """;
                    command.Parameters.AddWithValue("$start", startText);
                    command.Parameters.AddWithValue("$end", endText);
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                    {
                        var appId = reader.GetString(0);
                        var sessionStart = DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture);
                        var sessionEnd = DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture);
                        var clippedStart = sessionStart > rangeStart ? sessionStart : rangeStart;
                        var clippedEnd = sessionEnd < rangeEnd ? sessionEnd : rangeEnd;
                        if (clippedEnd <= clippedStart)
                            continue;

                        if (!counts.ContainsKey(appId))
                            counts[appId] = (reader.GetString(2), reader.GetString(1), 0);
                        durations.TryGetValue(appId, out var ticks);
                        durations[appId] = ticks + (clippedEnd - clippedStart).Ticks;
                    }
                }

                var rows = counts.Select(pair =>
                {
                    durations.TryGetValue(pair.Key, out var ticks);
                    return new AppUsageSummary(pair.Value.Category, pair.Value.AppName, pair.Value.Count,
                        ticks / TimeSpan.TicksPerSecond);
                });
                return sortBy switch
                {
                    "category" => (descending
                        ? rows.OrderByDescending(x => x.Category, StringComparer.CurrentCultureIgnoreCase)
                        : rows.OrderBy(x => x.Category, StringComparer.CurrentCultureIgnoreCase))
                        .ThenBy(x => x.AppName, StringComparer.CurrentCultureIgnoreCase).ToList(),
                    "name" => (descending
                        ? rows.OrderByDescending(x => x.AppName, StringComparer.CurrentCultureIgnoreCase)
                        : rows.OrderBy(x => x.AppName, StringComparer.CurrentCultureIgnoreCase))
                        .ThenBy(x => x.Category, StringComparer.CurrentCultureIgnoreCase).ToList(),
                    "duration" => (descending
                        ? rows.OrderByDescending(x => x.DurationSeconds)
                        : rows.OrderBy(x => x.DurationSeconds))
                        .ThenBy(x => x.AppName, StringComparer.CurrentCultureIgnoreCase).ToList(),
                    _ => (descending ? rows.OrderByDescending(x => x.Count) : rows.OrderBy(x => x.Count))
                        .ThenBy(x => x.AppName, StringComparer.CurrentCultureIgnoreCase).ToList()
                };
            }
        }

        public static void Clear()
        {
            lock (Sync)
            {
                using var connection = OpenConnection();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    DELETE FROM Events;
                    DELETE FROM AppSessions WHERE EndedAt IS NOT NULL;
                    UPDATE AppSessions
                    SET StartedAt = $timestamp, LastSeenAt = $timestamp
                    WHERE EndedAt IS NULL;
                    """;
                command.Parameters.AddWithValue("$timestamp", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                command.ExecuteNonQuery();
                _storedEventCount = 0;
                _writesUntilCleanup = 0;
            }
        }
    }

    private sealed class NameMapping
    {
        public NameMapping() { }

        public string ProcessName { get; set; } = "";
        public string WindowTitleContains { get; set; } = "";
        public string AppId { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string Category { get; set; } = "";

        public NameMapping Clone() => new()
        {
            ProcessName = ProcessName,
            WindowTitleContains = WindowTitleContains,
            AppId = AppId,
            DisplayName = DisplayName,
            Category = Category
        };
    }

    private sealed class AgentSettings
    {
        public AgentSettings() { }

        public List<NameMapping> NameMappings { get; set; } = new();
        public List<string> ExcludedProcesses { get; set; } = new();
        public List<string> ExcludedWindowClasses { get; set; } = new();
        public bool ListenLoopback { get; set; } = false;
        public string ListenIp { get; set; } = DefaultListenIp;
        public int ListenPort { get; set; } = DefaultListenPort;
        public string Token { get; set; } = DefaultToken;
        public bool RequireToken { get; set; } = true;

        public static AgentSettings CreateDefault()
        {
            var settings = new AgentSettings
            {
                ExcludedProcesses = new List<string>
                {
                    "Taskmgr", "SystemSettings", "WindowsTerminal", "OpenConsole", "conhost",
                    "cmd", "powershell", "pwsh", "LockApp", "LogonUI", "SearchHost",
                    "StartMenuExperienceHost", "ShellExperienceHost", "TextInputHost", "ScreenClippingHost"
                },
                ExcludedWindowClasses = new List<string>
                {
                    "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd"
                }
            };

            // Match the Minecraft window title locally first. The title is never transmitted.
            settings.NameMappings.Add(new NameMapping { ProcessName = "javaw", WindowTitleContains = "Minecraft", AppId = "minecraft", DisplayName = "Minecraft", Category = "游戏" });
            settings.NameMappings.Add(new NameMapping { ProcessName = "java", WindowTitleContains = "Minecraft", AppId = "minecraft", DisplayName = "Minecraft", Category = "游戏" });
            settings.NameMappings.Add(new NameMapping { ProcessName = "Minecraft.Windows", AppId = "minecraft", DisplayName = "Minecraft", Category = "游戏" });
            settings.NameMappings.Add(new NameMapping { ProcessName = "mstsc", AppId = "mstsc", DisplayName = "远程桌面连接", Category = "远程办公" });
            settings.NameMappings.Add(new NameMapping { ProcessName = "javaw", AppId = "javaw", DisplayName = "Java" });
            settings.NameMappings.Add(new NameMapping { ProcessName = "java", AppId = "java", DisplayName = "Java" });

            var friendlyNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Code"] = "Visual Studio Code",
                ["devenv"] = "Visual Studio",
                ["msedge"] = "Microsoft Edge",
                ["chrome"] = "Google Chrome",
                ["firefox"] = "Mozilla Firefox",
                ["brave"] = "Brave",
                ["Discord"] = "Discord",
                ["Telegram"] = "Telegram",
                ["QQ"] = "QQ",
                ["WeChat"] = "微信",
                ["steam"] = "Steam",
                ["Blender"] = "Blender",
                ["Photoshop"] = "Adobe Photoshop",
                ["Illustrator"] = "Adobe Illustrator",
                ["obs64"] = "OBS Studio",
                ["explorer"] = "文件资源管理器"
            };
            foreach (var item in friendlyNames)
                settings.NameMappings.Add(new NameMapping
                {
                    ProcessName = item.Key,
                    AppId = item.Key.ToLowerInvariant(),
                    DisplayName = item.Value,
                    Category = DefaultCategoryForProcess(item.Key)
                });

            return settings;
        }
    }

    private static AgentSettings CloneSettings(AgentSettings settings) => new()
    {
        NameMappings = settings.NameMappings.Select(x => x.Clone()).ToList(),
        ExcludedProcesses = settings.ExcludedProcesses.ToList(),
        ExcludedWindowClasses = settings.ExcludedWindowClasses.ToList(),
        ListenLoopback = settings.ListenLoopback,
        ListenIp = settings.ListenIp,
        ListenPort = settings.ListenPort,
        Token = settings.Token,
        RequireToken = settings.RequireToken
    };

    private static void NormalizeSettings(AgentSettings settings)
    {
        settings.NameMappings ??= new List<NameMapping>();
        settings.ExcludedProcesses ??= new List<string>();
        settings.ExcludedWindowClasses ??= new List<string>();
        settings.ListenIp = string.IsNullOrWhiteSpace(settings.ListenIp) ? DefaultListenIp : settings.ListenIp.Trim();
        settings.ListenPort = settings.ListenPort is >= 1 and <= 65535 ? settings.ListenPort : DefaultListenPort;
        settings.Token ??= "";
        if (settings.RequireToken && settings.Token.Length < 24)
            settings.Token = DefaultToken;

        settings.NameMappings = settings.NameMappings
            .Where(x => x is not null)
            .Select(x =>
            {
                x.ProcessName = NormalizeProcessName(x.ProcessName);
                x.WindowTitleContains = (x.WindowTitleContains ?? "").Trim();
                x.AppId = (x.AppId ?? "").Trim().ToLowerInvariant();
                x.DisplayName = (x.DisplayName ?? "").Trim();
                x.Category = string.IsNullOrWhiteSpace(x.Category)
                    ? DefaultCategoryForMapping(x)
                    : x.Category.Trim();
                return x;
            })
            .Where(x => x.ProcessName.Length > 0 && x.DisplayName.Length > 0)
            .ToList();

        settings.ExcludedProcesses = settings.ExcludedProcesses
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(NormalizeProcessName)
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        settings.ExcludedWindowClasses = settings.ExcludedWindowClasses
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string NormalizeProcessName(string? processName)
    {
        var value = (processName ?? "").Trim();
        if (value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            value = value[..^4];
        return value.Trim();
    }

    private static string DefaultCategoryForProcess(string processName) =>
        processName.ToLowerInvariant() switch
        {
            "code" or "devenv" or "java" or "javaw" => "开发",
            "msedge" or "chrome" or "firefox" or "brave" => "浏览器",
            "discord" or "telegram" or "qq" or "wechat" => "沟通",
            "steam" or "minecraft.windows" => "游戏",
            "blender" or "photoshop" or "illustrator" => "设计",
            "obs64" => "媒体",
            "explorer" => "系统",
            _ => "未分类"
        };

    private static string DefaultCategoryForMapping(NameMapping mapping)
    {
        if (string.Equals(mapping.DisplayName, "Minecraft", StringComparison.OrdinalIgnoreCase))
            return "游戏";
        if (string.Equals(mapping.ProcessName, "mstsc", StringComparison.OrdinalIgnoreCase))
            return "远程办公";
        return DefaultCategoryForProcess(mapping.ProcessName);
    }

    private static void LoadSettings()
    {
        try
        {
            Directory.CreateDirectory(DataDirectory);
            if (File.Exists(SettingsPath))
            {
                var loaded = JsonSerializer.Deserialize<AgentSettings>(File.ReadAllText(SettingsPath, Encoding.UTF8), SettingsJsonOptions);
                if (loaded is not null)
                {
                    NormalizeSettings(loaded);
                    Volatile.Write(ref _settings, loaded);
                    Log($"Loaded app mappings and exclusion rules from {SettingsPath}");
                    return;
                }
            }

            var defaults = AgentSettings.CreateDefault();
            SaveSettings(defaults);
            Log($"Created default settings at {SettingsPath}");
        }
        catch (Exception ex)
        {
            // Keep the source defaults in memory if the user's JSON file is malformed or inaccessible.
            Volatile.Write(ref _settings, AgentSettings.CreateDefault());
            Log($"Could not load settings; using defaults for this run: {ex}");
        }
    }

    private static void SaveSettings(AgentSettings settings)
    {
        NormalizeSettings(settings);
        Directory.CreateDirectory(DataDirectory);
        var tempPath = SettingsPath + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(settings, SettingsJsonOptions), new UTF8Encoding(false));
        File.Move(tempPath, SettingsPath, true);
        Volatile.Write(ref _settings, settings);
    }

    private sealed class UiListEditor
    {
        public Control Content { get; init; } = null!;
        public UiListBox Items { get; init; } = null!;
        public UiInput Input { get; init; } = null!;
        public Action? Relayout { get; init; }
    }

    private static UiListEditor CreateListEditor(string description, IEnumerable<string> values)
    {
        var root = new UiPanel();
        var hint = new UiLabel(description, muted: true) { AutoSize = false };
        var list = new UiListBox();
        var input = new UiInput { Placeholder = "输入条目后按回车添加" };
        var addButton = new UiButton("添加", UiIcons.Plus);
        var removeButton = new UiButton("删除选中项", UiIcons.Trash) { Danger = true };

        foreach (var value in values)
            list.Add(value);

        addButton.Click += (_, _) =>
        {
            var value = input.Text.Trim();
            if (value.Length == 0) return;
            if (!list.Items.Any(x => string.Equals(x, value, StringComparison.OrdinalIgnoreCase)))
                list.Add(value);
            input.Text = "";
            input.FocusInput();
        };
        input.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { addButton.PerformClick(); e.SuppressKeyPress = true; }
        };
        removeButton.Click += (_, _) => list.RemoveSelected();

        root.Controls.Add(list);
        root.Controls.Add(hint);
        root.Controls.Add(input);
        root.Controls.Add(addButton);
        root.Controls.Add(removeButton);

        void Relayout()
        {
            int S(int design) => UiTheme.Scale(design, root);
            var footerY = root.ClientSize.Height - S(56);
            hint.Bounds = new Rectangle(S(16), S(12), Math.Max(S(100), root.ClientSize.Width - S(32)), S(44));
            addButton.Location = new Point(S(16), footerY + S(2));
            removeButton.Location = new Point(addButton.Right + S(10), footerY + S(2));
            input.Bounds = new Rectangle(removeButton.Right + S(12), footerY,
                Math.Max(S(140), root.ClientSize.Width - removeButton.Right - S(28)), S(34));
            list.Bounds = new Rectangle(S(16), S(66), Math.Max(S(100), root.ClientSize.Width - S(32)),
                Math.Max(S(40), footerY - S(78)));
        }
        root.Resize += (_, _) => { if (!AcrylicSettingsForm.IsScaling) Relayout(); };
        Relayout();

        return new UiListEditor { Content = root, Items = list, Input = input, Relayout = Relayout };
    }

    private static UiGrid CreateLogGrid(params (string Property, string Header, float Weight)[] columns)
    {
        var grid = new UiGrid();
        foreach (var column in columns)
            grid.Columns.Add(new UiGridColumn
            {
                Title = column.Header,
                Property = column.Property,
                Weight = column.Weight
            });
        return grid;
    }

    private static string? GetPreferredLocalIPv4Address()
    {
        // Ask Windows routing which local IPv4 address it would use for an outbound
        // connection. UDP Connect does not send a packet, so this works without Internet access.
        try
        {
            using var socket = new System.Net.Sockets.Socket(
                System.Net.Sockets.AddressFamily.InterNetwork,
                System.Net.Sockets.SocketType.Dgram,
                System.Net.Sockets.ProtocolType.Udp);
            socket.Connect(new IPEndPoint(IPAddress.Parse("192.0.2.1"), 9));
            if (socket.LocalEndPoint is IPEndPoint local &&
                local.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                !IPAddress.IsLoopback(local.Address))
                return local.Address.ToString();
        }
        catch
        {
            // Fall back to enumerating active network interfaces below.
        }

        try
        {
            var candidates = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up &&
                            n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback &&
                            n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Tunnel)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                            !IPAddress.IsLoopback(a.Address) &&
                            !a.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                .Select(a => a.Address)
                .Distinct()
                .ToList();
            return candidates.FirstOrDefault()?.ToString();
        }
        catch
        {
            return null;
        }
    }

    private static bool IsLocalIPv4Address(IPAddress address)
    {
        try
        {
            return System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(x => x.GetIPProperties().UnicastAddresses)
                .Any(x => x.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                          x.Address.Equals(address));
        }
        catch
        {
            return false;
        }
    }

    private static void ShowSettingsEditor(bool openLogs = false)
    {
        var active = Volatile.Read(ref _settings);
        var working = CloneSettings(active);
        // This settings window should use the EXE icon, not the tray's optional custom icon.
        using var windowIcon = LoadExecutableIcon();
        var form = new AcrylicSettingsForm
        {
            Icon = windowIcon,
            StartPosition = FormStartPosition.CenterScreen,
            ShowInTaskbar = true,
            MinimizeBox = true,
            MinimumSize = new Size(openLogs ? 880 : 800, openLogs ? 620 : 540),
            Size = new Size(openLogs ? 1080 : 980, openLogs ? 760 : 660),
            DesignMinimumSize = new Size(openLogs ? 880 : 800, openLogs ? 620 : 540),
            DesignSize = new Size(openLogs ? 1080 : 980, openLogs ? 760 : 660)
        };

        var tabs = new UiTabs { Dock = DockStyle.Fill };
        form.Controls.Add(tabs);

        // Every page below positions its children by hand, so the design values
        // go through one DPI conversion and the pages keep the same margins and
        // gaps at 100%, 125% and 225%.
        int S(int design) => UiTheme.Scale(design, form);

        var saveButton = new UiButton("保存", UiIcons.Check) { Primary = true };
        var cancelButton = new UiButton("取消", UiIcons.XCrossed) { Ghost = true };
        var footer = new UiPanel { Dock = DockStyle.Bottom, Height = 68 };
        footer.Controls.Add(saveButton);
        footer.Controls.Add(cancelButton);
        void LayoutFooter()
        {
            var y = (footer.ClientSize.Height - saveButton.Height) / 2;
            saveButton.Location = new Point(footer.ClientSize.Width - saveButton.Width - S(22), y);
            cancelButton.Location = new Point(saveButton.Left - cancelButton.Width - S(10), y);
        }
        footer.Resize += (_, _) => { if (!AcrylicSettingsForm.IsScaling) LayoutFooter(); };
        form.Controls.Add(footer);
        form.SetTitle("Activity Agent 设置", "映射 · 监听 · 使用统计");

        // ---- 名称映射 ----
        var mappingPage = new UiPanel();
        var mappingHint = new UiLabel(
            "按进程名映射显示名称和分类；可选填写窗口标题关键词来精确区分同一个进程运行的不同软件。窗口标题只在本机用于识别，不会发送到服务器。",
            muted: true) { AutoSize = false };
        var mappings = working.NameMappings.Select(x => x.Clone()).ToList();
        var mappingGrid = new UiGrid { AllowEdit = true, MultiSelect = true };
        mappingGrid.Columns.Add(new UiGridColumn { Title = "进程名（不含 .exe）", Property = nameof(NameMapping.ProcessName), Weight = 90 });
        mappingGrid.Columns.Add(new UiGridColumn { Title = "窗口标题包含（可空）", Property = nameof(NameMapping.WindowTitleContains), Weight = 125 });
        mappingGrid.Columns.Add(new UiGridColumn { Title = "应用 ID（可空）", Property = nameof(NameMapping.AppId), Weight = 75 });
        mappingGrid.Columns.Add(new UiGridColumn { Title = "显示名称", Property = nameof(NameMapping.DisplayName), Weight = 100 });
        mappingGrid.Columns.Add(new UiGridColumn { Title = "应用分类", Property = nameof(NameMapping.Category), Weight = 70 });
        mappingGrid.SetDataSource(mappings);
        var addMappingButton = new UiButton("新增映射", UiIcons.Plus);
        var removeMappingButton = new UiButton("删除选中映射", UiIcons.Trash) { Danger = true };
        addMappingButton.Click += (_, _) =>
        {
            mappings.Add(new NameMapping());
            mappingGrid.Invalidate();
            mappingGrid.BeginEdit(mappings.Count - 1, 0);
        };
        removeMappingButton.Click += (_, _) => mappingGrid.RemoveSelectedRows();
        mappingPage.Controls.Add(mappingGrid);
        mappingPage.Controls.Add(addMappingButton);
        mappingPage.Controls.Add(removeMappingButton);
        mappingPage.Controls.Add(mappingHint);
        void LayoutMapping()
        {
            var footerY = mappingPage.ClientSize.Height - S(54);
            mappingHint.Bounds = new Rectangle(S(16), S(12),
                Math.Max(S(100), mappingPage.ClientSize.Width - S(32)), S(54));
            addMappingButton.Location = new Point(S(16), footerY + S(2));
            removeMappingButton.Location = new Point(addMappingButton.Right + S(10), footerY + S(2));
            mappingGrid.Bounds = new Rectangle(S(16), S(78),
                Math.Max(S(120), mappingPage.ClientSize.Width - S(32)), Math.Max(S(40), footerY - S(88)));
        }
        mappingPage.Resize += (_, _) => { if (!AcrylicSettingsForm.IsScaling) LayoutMapping(); };
        LayoutMapping();

        // ---- 排除列表 ----
        var processEditor = CreateListEditor(
            "当前前台进程名在此列表中时，不会更新显示。可填写 javaw、mstsc 等，不需要添加 .exe。",
            working.ExcludedProcesses);
        var classEditor = CreateListEditor(
            "当前窗口类在此列表中时，不会更新展示。一般不需要修改 Windows 默认项。",
            working.ExcludedWindowClasses);

        // ---- 应用统计 ----
        var appUsagePage = new UiPanel();
        var usageFilterButton = new UiButton("筛选", UiIcons.Filter) { IconSize = 14 };
        // AutoSize on a hand-drawn label is measured at device DPI and then
        // scaled again by the window, so these three get explicit bounds in the
        // layout pass instead.
        var usageFilterSummary = new UiLabel("时间：全部时间") { AutoSize = false };
        var usageTabs = new UiTabs();
        var appUsageGrid = CreateLogGrid(
            (nameof(AppUsageSummary.Category), "分类", 27f),
            (nameof(AppUsageSummary.AppName), "应用", 38f),
            (nameof(AppUsageSummary.Count), "次数", 15f),
            (nameof(AppUsageSummary.DurationSeconds), "时长", 20f));
        appUsageGrid.Columns[3].Format = item => item is AppUsageSummary usage ? FormatDuration(usage.DurationSeconds) : "";
        var usageChart = new UsageChartControl();
        usageTabs.AddPage("应用列表", appUsageGrid);
        usageTabs.AddPage("时长图表", usageChart);
        appUsagePage.Controls.Add(usageFilterButton);
        appUsagePage.Controls.Add(usageFilterSummary);
        appUsagePage.Controls.Add(usageTabs);
        void LayoutUsage()
        {
            usageFilterButton.Location = new Point(S(24), S(12));
            var summaryX = usageFilterButton.Right + S(12);
            usageFilterSummary.Bounds = new Rectangle(summaryX, S(12),
                Math.Max(S(140), appUsagePage.ClientSize.Width - summaryX - S(24)), usageFilterButton.Height);
            usageTabs.Bounds = new Rectangle(S(12), S(52),
                Math.Max(S(120), appUsagePage.ClientSize.Width - S(24)),
                Math.Max(S(100), appUsagePage.ClientSize.Height - S(64)));
        }
        appUsagePage.Resize += (_, _) => { if (!AcrylicSettingsForm.IsScaling) LayoutUsage(); };
        LayoutUsage();

        // ---- 最近记录 ----
        var logsPage = new UiPanel();
        var eventGrid = CreateLogGrid(
            (nameof(ActivityLogRow.Time), "时间", 24f),
            (nameof(ActivityLogRow.Type), "类型", 14f),
            (nameof(ActivityLogRow.Category), "分类", 15f),
            (nameof(ActivityLogRow.AppName), "应用", 20f),
            (nameof(ActivityLogRow.Message), "详情", 55f));
        var refreshLogsButton = new UiButton("刷新", UiIcons.ArrowRotateCcw) { IconSize = 14 };
        var clearLogsButton = new UiButton("清空日志", UiIcons.Trash) { Danger = true, IconSize = 14 };
        var retentionHint = new UiLabel("本机最多保留 20,000 条或最近 90 天记录。应用分类可在“名称映射”中编辑。", muted: true)
        {
            AutoSize = false
        };
        logsPage.Controls.Add(eventGrid);
        logsPage.Controls.Add(refreshLogsButton);
        logsPage.Controls.Add(clearLogsButton);
        logsPage.Controls.Add(retentionHint);
        void LayoutLogs()
        {
            var y = logsPage.ClientSize.Height - S(48);
            retentionHint.Location = new Point(S(16), S(10));
            retentionHint.Bounds = new Rectangle(S(16), S(10),
                Math.Max(S(120), logsPage.ClientSize.Width - S(32)), S(24));
            refreshLogsButton.Location = new Point(S(16), y);
            clearLogsButton.Location = new Point(refreshLogsButton.Right + S(10), y);
            eventGrid.Bounds = new Rectangle(S(16), S(40),
                Math.Max(S(120), logsPage.ClientSize.Width - S(32)), Math.Max(S(60), y - S(50)));
        }
        logsPage.Resize += (_, _) => { if (!AcrylicSettingsForm.IsScaling) LayoutLogs(); };
        LayoutLogs();

        DateTimeOffset? usageFrom = null;
        DateTimeOffset? usageTo = null;
        var usageRangeName = "全部时间";
        var usageSortBy = "count";
        var usageDescending = true;

        void UpdateUsageSortHeaders()
        {
            var keys = new Dictionary<string, string>
            {
                [nameof(AppUsageSummary.Category)] = "category",
                [nameof(AppUsageSummary.AppName)] = "name",
                [nameof(AppUsageSummary.Count)] = "count",
                [nameof(AppUsageSummary.DurationSeconds)] = "duration"
            };
            var titles = new Dictionary<string, string>
            {
                ["category"] = "分类", ["name"] = "应用", ["count"] = "次数", ["duration"] = "时长"
            };
            appUsageGrid.SortColumn = -1;
            for (var i = 0; i < appUsageGrid.Columns.Count; i++)
            {
                keys.TryGetValue(appUsageGrid.Columns[i].Property, out var key);
                titles.TryGetValue(key ?? "", out var title);
                // Sorting direction is drawn as an SVG chevron by UiGrid; never
                // append a text arrow glyph to the header.
                appUsageGrid.Columns[i].Title = title ?? "";
                if (key == usageSortBy)
                {
                    appUsageGrid.SortColumn = i;
                    appUsageGrid.SortDescending = usageDescending;
                }
            }
            appUsageGrid.Invalidate();
        }

        void RefreshLogData()
        {
            try
            {
                var usage = ActivityDatabase.GetAppUsage(usageFrom, usageTo, usageSortBy, usageDescending);
                appUsageGrid.SetDataSource(usage);
                usageChart.SetData(usage);
                UpdateUsageSortHeaders();
                eventGrid.SetDataSource(ActivityDatabase.GetRecentEvents());
            }
            catch (Exception ex)
            {
                Log($"Could not load activity history: {ex}");
                UiDialog.Show($"读取 SQLite 日志失败：\n{ex.Message}", "Activity Agent", UiDialogIcon.Error);
            }
        }

        void RefreshUsageFilterSummary() => usageFilterSummary.Text = $"时间：{usageRangeName}";

        void SetUsageRange(DateTimeOffset? from, DateTimeOffset? to, string name)
        {
            usageFrom = from;
            usageTo = to;
            usageRangeName = name;
            RefreshUsageFilterSummary();
            RefreshLogData();
        }

        usageFilterButton.Click += (_, _) =>
        {
            var entries = new List<UiMenuEntry>
            {
                new() { Text = "全部时间", IconSvg = UiIcons.History, Checked = usageRangeName == "全部时间", Action = () => SetUsageRange(null, null, "全部时间") }
            };
            void AddRange(string text, Func<DateTimeOffset, DateTimeOffset> start)
            {
                entries.Add(new UiMenuEntry
                {
                    Text = text,
                    IconSvg = UiIcons.Clock,
                    Checked = usageRangeName == text,
                    Action = () =>
                    {
                        var end = DateTimeOffset.UtcNow;
                        SetUsageRange(start(end), end, text);
                    }
                });
            }
            AddRange("最近一小时", end => end.AddHours(-1));
            AddRange("最近一天", end => end.AddDays(-1));
            AddRange("最近一周", end => end.AddDays(-7));
            AddRange("最近一月", end => end.AddMonths(-1));
            AddRange("最近一年", end => end.AddYears(-1));
            entries.Add(new UiMenuEntry { Separator = true });
            entries.Add(new UiMenuEntry
            {
                Text = "自定义日期范围…",
                IconSvg = UiIcons.Calendar,
                Action = () =>
                {
                    using var rangeForm = new CustomDateRangeForm(usageFrom, usageTo);
                    if (rangeForm.ShowDialog(form) == DialogResult.OK)
                    {
                        SetUsageRange(rangeForm.Start, rangeForm.End,
                            $"{rangeForm.Start:yyyy-MM-dd} 至 {rangeForm.End.AddTicks(-1):yyyy-MM-dd}");
                    }
                }
            });
            new UiMenuForm(entries).ShowAtCursor();
        };

        appUsageGrid.HeaderClick += (_, index) =>
        {
            var property = appUsageGrid.Columns[index].Property;
            var sortBy = property switch
            {
                nameof(AppUsageSummary.Category) => "category",
                nameof(AppUsageSummary.AppName) => "name",
                nameof(AppUsageSummary.Count) => "count",
                nameof(AppUsageSummary.DurationSeconds) => "duration",
                _ => ""
            };
            if (sortBy.Length == 0) return;
            usageDescending = sortBy == usageSortBy ? !usageDescending : true;
            usageSortBy = sortBy;
            RefreshLogData();
        };

        refreshLogsButton.Click += (_, _) => RefreshLogData();
        clearLogsButton.Click += (_, _) =>
        {
            if (!UiDialog.Confirm("确定清空所有运行日志和应用切换统计吗？此操作无法撤销。", "清空日志"))
                return;
            try
            {
                ActivityDatabase.Clear();
                RefreshLogData();
            }
            catch (Exception ex)
            {
                Log($"Could not clear activity history: {ex}");
                UiDialog.Show($"清空 SQLite 日志失败：\n{ex.Message}", "Activity Agent", UiDialogIcon.Error);
            }
        };

        // ---- 监听与 Token ----
        var networkPage = new UiPanel();
        var networkCard = new UiPanel { Card = true, Strong = true };
        networkPage.Controls.Add(networkCard);

        var listenLabel = new UiLabel("监听模式");
        var loopbackCheck = new UiCheckBox("仅回环地址 - 127.0.0.1，不校验 Token", working.ListenLoopback);
        var ipLabel = new UiLabel("本机局域网 IP · 只读");
        var detectedLanIp = GetPreferredLocalIPv4Address();
        var ipInput = new UiInput(detectedLanIp ?? "未检测到可用的局域网 IPv4 地址") { ReadOnly = true };
        var portLabel = new UiLabel("监听端口");
        var portInput = new UiNumberInput(working.ListenPort);
        var tokenCheckLabel = new UiLabel("启用 Token 校验");
        var requireTokenCheck = new UiCheckBox("请求连接必须提供正确 Token", working.RequireToken);
        var tokenLabel = new UiLabel("Token");
        var tokenInput = new UiInput(working.Token) { PasswordChar = '•' };
        var revealToken = new UiCheckBox("显示 Token");
        var networkHint = new UiLabel("修改监听模式、端口或 Token 并保存后，程序会自动重启以应用设置。", muted: true)
        {
            AutoSize = false
        };

        // The label column gets a fixed width: an AutoSize label is as wide as
        // its text, and a transparent control that overlaps a neighbour erases
        // whatever that neighbour painted underneath it.
        foreach (var label in new[] { listenLabel, ipLabel, portLabel, tokenCheckLabel, tokenLabel })
            label.AutoSize = false;

        networkCard.Controls.Add(listenLabel);
        networkCard.Controls.Add(loopbackCheck);
        networkCard.Controls.Add(ipLabel);
        networkCard.Controls.Add(ipInput);
        networkCard.Controls.Add(portLabel);
        networkCard.Controls.Add(portInput);
        networkCard.Controls.Add(tokenCheckLabel);
        networkCard.Controls.Add(requireTokenCheck);
        networkCard.Controls.Add(tokenLabel);
        networkCard.Controls.Add(tokenInput);
        networkCard.Controls.Add(revealToken);
        networkCard.Controls.Add(networkHint);
        void LayoutNetwork()
        {
            networkCard.Bounds = new Rectangle(S(16), S(12),
                Math.Max(S(300), networkPage.ClientSize.Width - S(32)),
                Math.Max(S(340), networkPage.ClientSize.Height - S(24)));
            var labelX = S(24);
            var valueX = S(288);
            var rowHeight = S(34);
            var labelWidth = Math.Max(S(120), valueX - labelX - S(16));
            int RowY(int index) => S(24 + 46 * index);

            void PlaceLabel(UiLabel label, int index) =>
                label.Bounds = new Rectangle(labelX, RowY(index) + (rowHeight - S(22)) / 2, labelWidth, S(22));

            void PlaceValue(Control control, int index, int height) =>
                control.Location = new Point(valueX, RowY(index) + (rowHeight - height) / 2);

            PlaceLabel(listenLabel, 0);
            PlaceValue(loopbackCheck, 0, loopbackCheck.Height);
            PlaceLabel(ipLabel, 1);
            ipInput.Bounds = new Rectangle(valueX, RowY(1),
                Math.Max(S(160), networkCard.ClientSize.Width - valueX - S(40)), rowHeight);
            PlaceLabel(portLabel, 2);
            portInput.Bounds = new Rectangle(valueX, RowY(2), S(180), rowHeight);
            PlaceLabel(tokenCheckLabel, 3);
            PlaceValue(requireTokenCheck, 3, requireTokenCheck.Height);
            PlaceLabel(tokenLabel, 4);
            tokenInput.Bounds = new Rectangle(valueX, RowY(4),
                Math.Max(S(160), networkCard.ClientSize.Width - valueX - S(40)), rowHeight);
            PlaceValue(revealToken, 5, revealToken.Height);
            networkHint.Bounds = new Rectangle(labelX, RowY(6),
                Math.Max(S(200), networkCard.ClientSize.Width - S(48)), S(46));
        }
        networkPage.Resize += (_, _) => { if (!AcrylicSettingsForm.IsScaling) LayoutNetwork(); };
        LayoutNetwork();

        void UpdateNetworkState()
        {
            ipInput.Enabled = !loopbackCheck.Checked;
            requireTokenCheck.Enabled = !loopbackCheck.Checked;
            tokenInput.Enabled = !loopbackCheck.Checked && requireTokenCheck.Checked;
            revealToken.Enabled = tokenInput.Enabled;
        }
        loopbackCheck.CheckedChanged += (_, _) => UpdateNetworkState();
        requireTokenCheck.CheckedChanged += (_, _) => UpdateNetworkState();
        revealToken.CheckedChanged += (_, _) => tokenInput.PasswordChar = revealToken.Checked ? '\0' : '•';
        UpdateNetworkState();

        tabs.AddPage("名称映射", mappingPage);
        tabs.AddPage("排除进程", processEditor.Content);
        tabs.AddPage("排除窗口类", classEditor.Content);
        var networkIndex = tabs.AddPageReturningIndex("监听与 Token", networkPage);
        var usageIndex = tabs.AddPageReturningIndex("应用统计", appUsagePage);
        var logsIndex = tabs.AddPageReturningIndex("最近记录", logsPage);
        tabs.SelectedIndexChanged += (_, _) =>
        {
            // This custom label can otherwise leak through the transparent
            // acrylic surface even while its tab page is hidden.
            retentionHint.Visible = tabs.SelectedIndex == logsIndex;
            if (tabs.SelectedIndex == logsIndex || tabs.SelectedIndex == usageIndex)
                RefreshLogData();
        };
        retentionHint.Visible = openLogs;
        if (openLogs) tabs.SelectedIndex = logsIndex;

        // One final layout pass with the device metrics, after the DPI scale.
        form.LayoutReady += (_, _) =>
        {
            LayoutMapping();
            LayoutUsage();
            LayoutLogs();
            LayoutNetwork();
            LayoutFooter();
            processEditor.Relayout?.Invoke();
            classEditor.Relayout?.Invoke();
        };

        cancelButton.Click += (_, _) =>
        {
            form.DialogResult = DialogResult.Cancel;
            form.Close();
        };

        saveButton.Click += (_, _) =>
        {
            try
            {
                mappingGrid.EndEdit();
                var validMappings = mappings
                    .Where(x => !string.IsNullOrWhiteSpace(x.ProcessName) ||
                                !string.IsNullOrWhiteSpace(x.WindowTitleContains) ||
                                !string.IsNullOrWhiteSpace(x.AppId) ||
                                !string.IsNullOrWhiteSpace(x.DisplayName))
                    .Select(x => x.Clone()).ToList();
                if (validMappings.Any(x => string.IsNullOrWhiteSpace(x.ProcessName) ||
                                           string.IsNullOrWhiteSpace(x.DisplayName)))
                {
                    tabs.SelectedIndex = 0;
                    UiDialog.Show("名称映射中的每一条规则都必须填写“进程名”和“显示名称”。",
                        "Activity Agent", UiDialogIcon.Warning);
                    return;
                }
                if (!int.TryParse(portInput.Text, out var port) || port < 1 || port > 65535)
                {
                    tabs.SelectedIndex = networkIndex;
                    UiDialog.Show("监听端口必须是 1 到 65535 之间的数字。", "Activity Agent", UiDialogIcon.Warning);
                    return;
                }

                working.NameMappings = validMappings;
                working.ExcludedProcesses = processEditor.Items.Items.ToList();
                working.ExcludedWindowClasses = classEditor.Items.Items.ToList();

                var detectedLanIpAtSave = GetPreferredLocalIPv4Address();
                if (!loopbackCheck.Checked && string.IsNullOrWhiteSpace(detectedLanIpAtSave))
                {
                    tabs.SelectedIndex = networkIndex;
                    UiDialog.Show("未检测到可用的本机局域网 IPv4 地址。", "Activity Agent", UiDialogIcon.Warning);
                    return;
                }
                if (!loopbackCheck.Checked && requireTokenCheck.Checked && tokenInput.Text.Trim().Length < 24)
                {
                    tabs.SelectedIndex = networkIndex;
                    UiDialog.Show("启用 Token 校验时，Token 至少需要 24 个字符。", "Activity Agent", UiDialogIcon.Warning);
                    return;
                }

                working.ListenLoopback = loopbackCheck.Checked;
                working.ListenIp = detectedLanIpAtSave ?? working.ListenIp;
                working.ListenPort = port;
                working.RequireToken = requireTokenCheck.Checked;
                working.Token = tokenInput.Text.Trim();
                SaveSettings(working);
                Log("App name mappings and exclusion lists updated.");
                trayIconSafeNotify("Activity Agent", "映射、排除与设置已保存");
                var listenerSettingsChanged =
                    working.ListenLoopback != active.ListenLoopback ||
                    working.ListenIp != active.ListenIp ||
                    working.ListenPort != active.ListenPort ||
                    working.RequireToken != active.RequireToken ||
                    working.Token != active.Token;

                form.DialogResult = DialogResult.OK;
                form.Close();

                if (listenerSettingsChanged)
                {
                    UiDialog.Show(
                        "设置已保存。监听地址、端口或 Token 配置已更改，程序将自动重启以应用设置。",
                        "Activity Agent", UiDialogIcon.Info);
                    RestartApplication();
                }
            }
            catch (Exception ex)
            {
                Log($"Could not save settings: {ex}");
                UiDialog.Show($"保存设置失败：\n{ex.Message}", "Activity Agent", UiDialogIcon.Error);
            }
        };

        using (form)
            form.ShowDialog();
    }    private static string FormatDuration(long seconds)
    {
        var duration = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return duration.Days > 0
            ? $"{duration.Days}天 {duration.Hours:00}:{duration.Minutes:00}:{duration.Seconds:00}"
            : $"{duration.Hours:00}:{duration.Minutes:00}:{duration.Seconds:00}";
    }

    private static GraphicsPath CreateRoundedRectanglePath(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath();
        var diameter = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
        if (diameter <= 0)
        {
            path.AddRectangle(bounds);
            return path;
        }

        var arc = new Rectangle(bounds.Location, new Size(diameter, diameter));
        path.AddArc(arc, 180, 90);
        arc.X = bounds.Right - diameter;
        path.AddArc(arc, 270, 90);
        arc.Y = bounds.Bottom - diameter;
        path.AddArc(arc, 0, 90);
        arc.X = bounds.Left;
        path.AddArc(arc, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static void FillRoundedRectangle(Graphics graphics, Brush brush, Rectangle bounds, int radius)
    {
        using var path = CreateRoundedRectanglePath(bounds, radius);
        graphics.FillPath(brush, path);
    }

    private static void DrawRoundedRectangle(Graphics graphics, Pen pen, Rectangle bounds, int radius)
    {
        using var path = CreateRoundedRectanglePath(bounds, radius);
        graphics.DrawPath(pen, path);
    }

    private static bool IsLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            // Follow the app theme setting. This is what the user changes in
            // Windows "choose your default app mode"; the taskbar/system mode
            // must not force a dark settings window.
            return Convert.ToInt32(key?.GetValue("AppsUseLightTheme", 1) ?? 1) != 0;
        }
        catch
        {
            return true;
        }
    }

    private class AcrylicSettingsForm : Form
    {
        private const int WmSetCursor = 0x0020;
        private const int WmNcHitTest = 0x0084;
        private const int WmMouseMove = 0x0200;
        private const int WmNcCalcSize = 0x0083;
        private const int WmNcMouseMove = 0x00A0;
        private const int WmNcMouseLeave = 0x02A2;
        private const int WmLButtonDown = 0x0201;
        private const int WmLButtonUp = 0x0202;
        private const int WmNcLButtonDown = 0x00A1;
        private const int WmNcLButtonUp = 0x00A2;
        private const int HtCaption = 2;
        private const int HtClient = 1;
        private const int HtLeft = 10;
        private const int HtRight = 11;
        private const int HtTop = 12;
        private const int HtTopLeft = 13;
        private const int HtTopRight = 14;
        private const int HtBottom = 15;
        private const int HtBottomLeft = 16;
        private const int HtBottomRight = 17;
        private const int SysCommand = 0x0112;
        private const int ScMinimize = 0xF020;
        private const int ScMaximize = 0xF030;
        private const int ScRestore = 0xF120;
        private const int ScClose = 0xF060;
        // Design metrics copied from a native Windows 11 caption at 96 DPI so the
        // strip is indistinguishable from a system-drawn one. They are converted
        // to device pixels by S() on every use.
        private const int TitleBarHeight = 32;
        private const int CaptionButtonWidth = 46;
        private const int CaptionIconLeft = 13;
        private const int CaptionIconSize = 16;
        private const int CaptionIconGap = 7;

        private System.Windows.Forms.Timer? _blurTimer;
        private Padding _windowInset = Padding.Empty;
        private int _titleHover = -1;
        // Docked children own the mouse on the left/right/bottom border. A
        // per-child window subclass lets the form's hit test win there without
        // adding an overlay (which would mask the acrylic) or a global mouse
        // hook (which was tried and abandoned).
        private readonly Dictionary<Control, ChildEdgeHook> _childEdgeHooks = new();

        public AcrylicSettingsForm()
        {
            // A standard overlapped window (WS_CAPTION + WS_THICKFRAME) is what
            // DWM animates on open/close/minimize/maximize, and what Windows 11
            // offers snap layouts for. WM_NCCALCSIZE then reports a zero-sized
            // non-client area, so the native frame is never painted and the one
            // acrylic surface still covers the title bar and the content alike.
            FormBorderStyle = FormBorderStyle.Sizable;
            // No legacy sizing grip in the corner: the window has no native frame
            // for it to belong to.
            SizeGripStyle = SizeGripStyle.Hide;
            // Standalone windows stay off the taskbar by default; the real
            // settings/dialog windows opt in via ShowInTaskbar = true. Menus,
            // the tray popup and message dialogs keep this disabled.
            ShowInTaskbar = false;
            // Every window in the app carries the executable's own icon; child
            // dialogs inherit it instead of falling back to a stock system icon.
            Icon = AppIcon;
            // The whole UI is authored at 96 DPI in fixed pixels. There is
            // exactly one conversion: ApplyDpiScale in OnLoad, and the ratio
            // pass in OnDpiChanged. Leaving WinForms' AutoScaleMode on as well
            // made a window reopened after a live scale switch scale twice
            // (980x660 -> ~1531x1031 at 125%). GDI+ resolves point sizes per
            // device DPI on its own, so only layout rectangles need converting.
            AutoScaleMode = AutoScaleMode.None;
            AutoScaleDimensions = new SizeF(96F, 96F);
            DoubleBuffered = true;
            ResizeRedraw = true;
            KeyPreview = true;
            BackColor = UiTheme.ControlBack;
            ForeColor = UiTheme.Text;
            Font = UiTheme.Font;

            UiNative.PrepareCaptionWindow(this);

            _blurTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _blurTimer.Tick += (_, _) =>
            {
                if (!IsDisposed && Visible) UiNative.ApplyBlur(Handle);
            };
            _blurTimer.Start();

            Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        }

        private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
        {
            if (IsDisposed || !IsHandleCreated)
                return;
            if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.VisualStyle or UserPreferenceCategory.Color))
                return;
            if (UiTheme.Light == IsLightTheme())
                return;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed) return;
                    UiTheme.Refresh();
                    ApplyThemeRecursive(this);
                    UiNative.ApplyBlur(Handle);
                    Invalidate(true);
                }));
            }
            catch { }
        }

        protected override void OnControlAdded(ControlEventArgs e)
        {
            base.OnControlAdded(e);
            // Any control added later (for example an inline grid editor) must
            // stay transparent too, otherwise it punches a solid hole in the blur.
            if (e.Control is not null)
            {
                ApplyThemeRecursive(e.Control);
                HookEdgeChildren(e.Control);
            }
        }

        /// <summary>
        /// Subclasses every child HWND so an edge press reaches the form even
        /// when a docked page or footer covers that edge. No control is added
        /// and nothing is painted, so the single acrylic surface is untouched.
        /// </summary>
        private void HookEdgeChildren(Control child)
        {
            if (_childEdgeHooks.ContainsKey(child))
                return;
            var hook = new ChildEdgeHook(this, child);
            _childEdgeHooks.Add(child, hook);
            if (child.IsHandleCreated)
                hook.AssignHandle(child.Handle);
            else
                child.HandleCreated += (_, _) =>
                {
                    if (hook.Handle == nint.Zero && !child.IsDisposed)
                        hook.AssignHandle(child.Handle);
                };
            child.ControlAdded += (_, args) =>
            {
                if (args.Control is not null)
                    HookEdgeChildren(args.Control);
            };
            foreach (Control nested in child.Controls)
                HookEdgeChildren(nested);
        }

        /// <summary>Resize hit code for a client point, or 0 when it is not an edge.</summary>
        internal int ResizeEdgeAt(Point clientPoint)
        {
            var hit = HitTestClient(clientPoint);
            return IsResizeEdge(hit) ? hit : 0;
        }

        internal void StartManualResize(int edge)
        {
            if (WindowState != FormWindowState.Normal)
                return;
            _resizeEdge = edge;
            _resizeStart = Bounds;
            _resizeStartScreen = Cursor.Position;
            Capture = true;
        }

        private sealed class ChildEdgeHook : NativeWindow
        {
            private readonly AcrylicSettingsForm _form;
            private readonly Control _child;

            public ChildEdgeHook(AcrylicSettingsForm form, Control child)
            {
                _form = form;
                _child = child;
            }

            protected override void WndProc(ref Message m)
            {
                if (!_form.IsDisposed && _form.WindowState == FormWindowState.Normal)
                {
                    // WM_LBUTTONDOWN carries child-client coordinates; convert
                    // through the child before asking the form for the edge.
                    // The form then owns the captured mouse loop, which resizes
                    // both axes of a corner together (Windows' own modal loop
                    // on a child HWND only moves one axis).
                    if (m.Msg == WmLButtonDown)
                    {
                        var screen = _child.PointToScreen(MessagePoint(m.LParam));
                        var edge = _form.ResizeEdgeAt(_form.PointToClient(screen));
                        if (edge != 0)
                        {
                            _form.StartManualResize(edge);
                            m.Result = nint.Zero;
                            return;
                        }
                    }
                    else if (m.Msg == WmSetCursor)
                    {
                        // A docked child sees the cursor first. Claim it only on
                        // the resize band; otherwise the child keeps its own
                        // Hand / IBeam / default cursor untouched.
                        var edge = _form.ResizeEdgeAt(_form.PointToClient(Cursor.Position));
                        var resizeCursor = ResizeCursor(edge);
                        if (resizeCursor is not null)
                        {
                            Cursor.Current = resizeCursor;
                            m.Result = (nint)1;
                            return;
                        }
                    }
                }
                base.WndProc(ref m);
            }
        }

        private static void ApplyThemeRecursive(Control parent)
        {
            try { parent.BackColor = Color.Transparent; }
            catch { /* standard controls without transparent support keep their fill */ }
            parent.ForeColor = UiTheme.Text;
            parent.Invalidate(true);
            foreach (Control child in parent.Controls)
                ApplyThemeRecursive(child);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
                _blurTimer?.Dispose();
                foreach (var hook in _childEdgeHooks.Values)
                {
                    if (hook.Handle != nint.Zero)
                        hook.ReleaseHandle();
                }
                _childEdgeHooks.Clear();
            }
            base.Dispose(disposing);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            UiNative.ApplyBlur(Handle);
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            UiTheme.FontDpi = EffectiveDpi;
            // AutoScaleMode is None, so this is the only initial conversion:
            // every design value below is multiplied by factor exactly once.
            ApplyDpiScale();
            ApplyDesignBounds();
            FitToWorkArea();
            ApplyThemeRecursive(this);
            UpdateMaximizedPadding();
            OnDpiScaled();
            // Hand-laid-out pages get one final pass with device metrics, after
            // the tree has been scaled and nothing will scale it again.
            LayoutReady?.Invoke(this, EventArgs.Empty);
            _lastDpi = EffectiveDpi;
        }

        /// <summary>
        /// A window moved to a monitor with a different scale must end up exactly
        /// as if it had been created at that scale. WinForms' base implementation
        /// resizes the window to the event's suggested rectangle; that geometry
        /// is discarded here and every value is rebuilt from the 96-DPI design.
        /// </summary>
        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            IsScaling = true;
            try { base.OnDpiChanged(e); }
            finally { IsScaling = false; }

            // Re-rasterize every text font at the new real DPI. Graphics.DpiX
            // stays at the process-start value on this OS, so waiting for a
            // paint with the stale HDC metric would keep the old text size.
            UiTheme.FontDpi = EffectiveDpi;

            var newDpi = e.DeviceDpiNew;
            var changed = _lastDpi <= 0 || newDpi != _lastDpi;

            // The control tree was converted at load time by new/old. WinForms
            // already changed Bounds in base.OnDpiChanged, so scale only the
            // children by that ratio, then re-derive the outer bounds from design.
            var oldDpi = e.DeviceDpiOld > 0 ? e.DeviceDpiOld : (_lastDpi > 0 ? _lastDpi : newDpi);
            _lastDpi = newDpi;
            // Only scale the tree when the DPI really changed. A duplicate event
            // must not multiply the already-correct child bounds again.
            if (changed && oldDpi != newDpi)
            {
                var ratio = (float)newDpi / oldDpi;
                IsScaling = true;
                SuspendLayout();
                try { Scale(new SizeF(ratio, ratio)); }
                finally { IsScaling = false; }
                ResumeLayout(true);
            }

            // Always rebuild the outer bounds from the 96-DPI design: base has
            // already moved/resized the window to the suggested rectangle.
            ApplyDesignBounds();
            FitToWorkArea();
            UpdateMaximizedPadding();
            OnDpiScaled();
            LayoutReady?.Invoke(this, EventArgs.Empty);
            UiNative.ApplyBlur(Handle);
            Invalidate(true);
        }

        private int _lastDpi;

        /// <summary>Raised once after the DPI scaling pass, for hand-written layouts.</summary>
        public event EventHandler? LayoutReady;

        /// <summary>
        /// Scales a 96-DPI design value with the window's real DPI. DeviceDpi is
        /// a cached WinForms value that can lag a live scale switch; GDI+ paints
        /// with the HDC's DPI (g.DpiX), which is the same value GetDpiForWindow
        /// reports. Using it here is what keeps layout and text on one scale.
        /// </summary>
        protected int S(int logical) => Math.Max(1, (int)Math.Round(logical * EffectiveDpi / 96.0));

        internal int EffectiveDpi
        {
            get
            {
                var windowDpi = IsHandleCreated ? UiNative.WindowDpi(Handle) : 0;
                return windowDpi > 0 ? windowDpi : Math.Max(96, DeviceDpi);
            }
        }

        private bool _dpiScaled;

        // 96-DPI design bounds. WinForms derives outer Size from the scaled
        // client area plus the current frame metrics, which lands a few pixels
        // short of design*factor. Keeping the design values here makes the
        // window and its minimum exact at every scale, and gives DPI changes a
        // source that is never already scaled.
        internal Size? DesignSize { get; set; }
        internal Size? DesignMinimumSize { get; set; }

        private void ApplyDesignBounds()
        {
            if (DesignMinimumSize is { } minimum)
                MinimumSize = new Size(S(minimum.Width), S(minimum.Height));
            if (DesignSize is { } size)
                Size = new Size(S(size.Width), S(size.Height));
        }

        /// <summary>
        /// The single 96-DPI-to-device conversion for a newly created window.
        /// Control.Scale walks docked and anchored children for us; Padding is
        /// the one metric it leaves alone, so it is corrected explicitly.
        /// </summary>
        private void ApplyDpiScale()
        {
            if (_dpiScaled)
                return;
            _dpiScaled = true;
            var factor = EffectiveDpi / 96f;
            if (Math.Abs(factor - 1f) < 0.01f)
                return;
            IsScaling = true;
            SuspendLayout();
            try
            {
                Scale(new SizeF(factor, factor));
                Padding = new Padding(S(Padding.Left), S(Padding.Top), S(Padding.Right), S(Padding.Bottom));
            }
            finally
            {
                IsScaling = false;
            }
            ResumeLayout(true);
        }

        /// <summary>
        /// True while WinForms is scaling the control tree. Scale resizes every
        /// child, which fires the Resize handlers that lay those children out by
        /// hand; letting them run mid-scale makes them write device-pixel bounds
        /// that Scale then multiplies a second time. Handlers check this and the
        /// same layout is repeated once the scale pass is over.
        /// </summary>
        internal static bool IsScaling { get; private set; }

        /// <summary>Runs after the tree is scaled, so layout handlers can recompute
        /// their positions with the scaled metrics.</summary>
        protected virtual void OnDpiScaled() { }

        /// <summary>
        /// Scaling happens after StartPosition has already placed the window, so
        /// the scaled window can hang off the screen. Re-centre it on its parent
        /// (or the work area) and cap it to the monitor.
        /// </summary>
        private void FitToWorkArea()
        {
            var work = Screen.FromHandle(Handle).WorkingArea;
            var width = Math.Min(Width, work.Width);
            var height = Math.Min(Height, work.Height);

            int x, y;
            if (StartPosition == FormStartPosition.CenterParent && Owner is not null)
            {
                var owner = Owner.Bounds;
                x = owner.Left + (owner.Width - width) / 2;
                y = owner.Top + (owner.Height - height) / 2;
            }
            else
            {
                x = work.Left + (work.Width - width) / 2;
                y = work.Top + (work.Height - height) / 2;
            }

            x = Math.Max(work.Left, Math.Min(x, work.Right - width));
            y = Math.Max(work.Top, Math.Min(y, work.Bottom - height));

            var bounds = new Rectangle(x, y, width, height);
            if (Bounds != bounds)
                Bounds = bounds;
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            UpdateMaximizedPadding();
            Invalidate(new Rectangle(0, 0, ClientSize.Width, TitleBottom));
        }

        /// <summary>Top of the title strip inside the client area.</summary>
        private int TitleTop => _windowInset.Top;

        /// <summary>Bottom edge of the title strip inside the client area.</summary>
        private int TitleBottom => _windowInset.Top + TitleBarPx;

        /// <summary>Height of the caption strip, for dialogs that lay out by hand.</summary>
        protected int TitleStripHeight => TitleBarPx;

        /// <summary>
        /// Windows sizes a maximized framed window to the work area plus the
        /// frame on every side. The client still covers the whole window, so the
        /// overflowing strip is folded into Padding instead of being clipped:
        /// the title bar lands on the top edge and the last row of content stays
        /// above the taskbar.
        /// </summary>
        private void UpdateMaximizedPadding()
        {
            if (!IsHandleCreated)
                return;

            var inset = Padding.Empty;
            if (WindowState == FormWindowState.Maximized && UiNative.TryGetWorkArea(Handle, out var work))
            {
                var bounds = Bounds;
                inset = new Padding(
                    Math.Max(0, work.Left - bounds.Left),
                    Math.Max(0, work.Top - bounds.Top),
                    Math.Max(0, bounds.Right - work.Right),
                    Math.Max(0, bounds.Bottom - work.Bottom));
            }

            _windowInset = inset;
            var padding = new Padding(inset.Left, inset.Top + TitleBarPx, inset.Right, inset.Bottom);
            if (Padding != padding)
                Padding = padding;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            UiNative.ApplyBlur(Handle);
            Invalidate(true);
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            UiNative.ApplyBlur(Handle);
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            UiNative.ApplyBlur(Handle);
        }


        // Deliberately empty: the acrylic backdrop shows through wherever the
        // form paints nothing, so the surface must stay untouched and only the
        // title bar glyphs are drawn on top.
        protected override void OnPaintBackground(PaintEventArgs e) { }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            DrawTitleBar(e.Graphics);
        }

        /// <summary>Dialogs show only the close button, exactly like native Windows dialogs.</summary>
        protected virtual bool ShowMinMaxButtons => true;

        private int CaptionSlotCount => ShowMinMaxButtons ? 3 : 1;

        private int CaptionStripWidth => CaptionSlotCount * CaptionWidthPx;

        private int TitleBarPx => S(TitleBarHeight);

        private int CaptionWidthPx => S(CaptionButtonWidth);

        /// <summary>
        /// One slot per caption button, flush to the right edge of the window and
        /// filling the strip from top to bottom. The window's DWM corner clips
        /// the last slot, so no separate inset is painted around it.
        /// </summary>
        private Rectangle CaptionSlotBounds(int slot) =>
            new(ClientSize.Width - _windowInset.Right - (CaptionSlotCount - slot) * CaptionWidthPx,
                TitleTop,
                CaptionWidthPx, TitleBarPx);

        private int CaptionSlotAt(Point point)
        {
            for (var slot = 0; slot < CaptionSlotCount; slot++)
                if (CaptionSlotBounds(slot).Contains(point))
                    return slot;
            return -1;
        }

        /// <summary>0 = minimize, 1 = maximize/restore, 2 = close.</summary>
        private int CaptionKindAt(Point point)
        {
            var slot = CaptionSlotAt(point);
            if (slot < 0)
                return -1;
            return ShowMinMaxButtons ? slot : 2;
        }

        private int CaptionKindForSlot(int slot) => ShowMinMaxButtons ? slot : 2;

        private void SetTitleHover(int kind)
        {
            if (_titleHover == kind)
                return;
            _titleHover = kind;
            Invalidate(new Rectangle(0, TitleTop, ClientSize.Width, TitleBarPx));
        }

        private int HitTestClient(Point point)
        {
            var y = point.Y - TitleTop;
            var inCaption = y >= 0 && y < TitleBarPx;

            // The frame was removed from the layout, but the window still needs
            // resize handles. Their width/height come from the same system
            // metrics Windows uses for a native sizable frame, resolved at this
            // window's own DPI. This is hit-testing only: nothing is painted and
            // nothing is added to the layout, so the surface stays identical.
            var left = false;
            var right = false;
            var top = false;
            var bottom = false;
            if (WindowState != FormWindowState.Maximized)
            {
                var gripX = UiNative.ResizeGripWidth(DeviceDpi);
                var gripY = UiNative.ResizeGripHeight(DeviceDpi);
                left = point.X < _windowInset.Left + gripX;
                right = point.X >= ClientSize.Width - _windowInset.Right - gripX;
                top = point.Y < _windowInset.Top + gripY;
                bottom = point.Y >= ClientSize.Height - _windowInset.Bottom - gripY;

                // Corners come first, even over the caption strip: a native
                // frame puts the diagonal grip outside the caption buttons, and
                // this is what makes the top corners reachable at all.
                if (top && left) return HtTopLeft;
                if (top && right) return HtTopRight;
                if (bottom && left) return HtBottomLeft;
                if (bottom && right) return HtBottomRight;
            }

            // Never report HTMINBUTTON / HTMAXBUTTON / HTCLOSE: DWM paints its
            // own glyphs and hover fill for those codes on top of ours. Keep the
            // buttons ahead of the straight edge grips so their full width stays
            // clickable, exactly as on a system-drawn frame.
            if (inCaption && CaptionSlotAt(point) >= 0)
                return HtCaption;

            if (WindowState != FormWindowState.Maximized)
            {
                if (left) return HtLeft;
                if (right) return HtRight;
                if (top) return HtTop;
                if (bottom) return HtBottom;
            }

            if (inCaption)
                return HtCaption;
            return HtClient;
        }

        private static bool IsResizeEdge(int hit) => hit is >= HtLeft and <= HtBottomRight;

        /// <summary>The cursor a native sizable frame shows for each hit code.</summary>
        private static Cursor? ResizeCursor(int hit) => hit switch
        {
            HtLeft or HtRight => Cursors.SizeWE,
            HtTop or HtBottom => Cursors.SizeNS,
            HtTopLeft or HtBottomRight => Cursors.SizeNWSE,
            HtTopRight or HtBottomLeft => Cursors.SizeNESW,
            _ => null
        };

        private int _resizeEdge;
        private Rectangle _resizeStart;
        private Point _resizeStartScreen;

        /// <summary>
        /// Applies a manual resize while the form holds mouse capture. Each axis
        /// is clamped independently to the scaled design minimum, so a corner
        /// drag can stop on one axis and still move on the other without ever
        /// producing a negative or content-clipping size.
        /// </summary>
        private void UpdateResize()
        {
            if (_resizeEdge == 0)
                return;
            var dx = Cursor.Position.X - _resizeStartScreen.X;
            var dy = Cursor.Position.Y - _resizeStartScreen.Y;
            var bounds = _resizeStart;
            var minWidth = Math.Max(MinimumSize.Width, S(240));
            var minHeight = Math.Max(MinimumSize.Height, S(180));

            if (_resizeEdge is HtLeft or HtTopLeft or HtBottomLeft)
            {
                var width = bounds.Width - dx;
                if (width >= minWidth) { bounds.X += dx; bounds.Width = width; }
            }
            if (_resizeEdge is HtRight or HtTopRight or HtBottomRight)
                bounds.Width = Math.Max(minWidth, bounds.Width + dx);
            if (_resizeEdge is HtTop or HtTopLeft or HtTopRight)
            {
                var height = bounds.Height - dy;
                if (height >= minHeight) { bounds.Y += dy; bounds.Height = height; }
            }
            if (_resizeEdge is HtBottom or HtBottomLeft or HtBottomRight)
                bounds.Height = Math.Max(minHeight, bounds.Height + dy);

            Bounds = bounds;
            UpdateMaximizedPadding();
        }

        private bool EndResize()
        {
            if (_resizeEdge == 0)
                return false;
            _resizeEdge = 0;
            if (Capture) Capture = false;
            return true;
        }

        private int _captionPressed = -1;

        private static Point MessagePoint(nint lParam)
        {
            var raw = (long)lParam;
            return new Point(unchecked((short)raw), unchecked((short)(raw >> 16)));
        }

        /// <summary>Handles a press on one of our own caption buttons.</summary>
        private bool PressCaptionButton(Point clientPoint)
        {
            var kind = CaptionKindAt(clientPoint);
            if (kind < 0)
                return false;
            _captionPressed = kind;
            SetTitleHover(kind);
            Capture = true;
            return true;
        }

        private void ReleaseCaptionButton(Point clientPoint, bool invoke)
        {
            var pressed = _captionPressed;
            _captionPressed = -1;
            if (pressed < 0)
                return;
            if (Capture) Capture = false;
            SetTitleHover(-1);
            if (!invoke || pressed != CaptionKindAt(clientPoint))
                return;
            var command = pressed switch
            {
                0 => ScMinimize,
                1 => WindowState == FormWindowState.Maximized ? ScRestore : ScMaximize,
                _ => ScClose
            };
            _ = UiNative.SendMessage(Handle, SysCommand, (nint)command, nint.Zero);
        }

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case WmSetCursor:
                    // WM_NCHITTEST only decides what a press does; the cursor is
                    // chosen here. Only claim the border, and leave every other
                    // cursor (links, text input, caption buttons) to the child.
                    if (WindowState == FormWindowState.Normal)
                    {
                        var cursorHit = HitTestClient(PointToClient(Cursor.Position));
                        var resizeCursor = ResizeCursor(cursorHit);
                        if (resizeCursor is not null)
                        {
                            Cursor.Current = resizeCursor;
                            m.Result = (nint)1;
                            return;
                        }
                    }
                    break;

                case WmNcCalcSize:
                    if (m.WParam != nint.Zero)
                    {
                        // Client area == window rect. The native frame is never
                        // painted, so the acrylic sheet stays uniform from the
                        // title bar down to the last pixel.
                        m.Result = nint.Zero;
                        return;
                    }
                    break;

                case WmNcHitTest:
                {
                    var hit = HitTestClient(PointToClient(MessagePoint(m.LParam)));
                    m.Result = (nint)hit;
                    return;
                }

                case WmLButtonDown:
                    // Client messages already carry client coordinates.
                    {
                        var client = MessagePoint(m.LParam);
                        // HitTestClient gives the diagonal grips priority over
                        // the caption buttons, so test it before the buttons to
                        // keep the top-right corner resizable.
                        var edge = HitTestClient(client);
                        if (IsResizeEdge(edge))
                        {
                            StartManualResize(edge);
                            m.Result = nint.Zero;
                            return;
                        }
                        if (PressCaptionButton(client))
                        {
                            m.Result = nint.Zero;
                            return;
                        }
                    }
                    break;

                case WmLButtonUp:
                    if (EndResize())
                    {
                        m.Result = nint.Zero;
                        return;
                    }
                    if (_captionPressed >= 0)
                    {
                        ReleaseCaptionButton(MessagePoint(m.LParam), invoke: true);
                        m.Result = nint.Zero;
                        return;
                    }
                    break;

                case WmNcLButtonDown:
                    {
                        var client = PointToClient(MessagePoint(m.LParam));
                        // Same corner priority as the client path: without this,
                        // the close slot swallowed the top-right resize grip.
                        var ncEdge = HitTestClient(client);
                        if (IsResizeEdge(ncEdge))
                        {
                            StartManualResize(ncEdge);
                            m.Result = nint.Zero;
                            return;
                        }
                        if (PressCaptionButton(client))
                        {
                            m.Result = nint.Zero;
                            return;
                        }
                    }
                    break;

                case WmNcLButtonUp:
                    if (EndResize())
                    {
                        m.Result = nint.Zero;
                        return;
                    }
                    if (_captionPressed >= 0)
                    {
                        ReleaseCaptionButton(PointToClient(MessagePoint(m.LParam)), invoke: true);
                        m.Result = nint.Zero;
                        return;
                    }
                    break;

                case WmNcMouseMove:
                    // The strip reports HTCAPTION, so Windows sends non-client
                    // mouse messages here even though there is no frame.
                    _ = UiNative.TrackMouseLeave(Handle);
                    if (_resizeEdge != 0)
                    {
                        UpdateResize();
                        m.Result = nint.Zero;
                        return;
                    }
                    SetTitleHover(CaptionKindAt(PointToClient(MessagePoint(m.LParam))));
                    break;

                case WmNcMouseLeave:
                    SetTitleHover(-1);
                    break;

                case WmMouseMove:
                    // Some DWM states still deliver the move as a client message.
                    _ = UiNative.TrackMouseLeave(Handle);
                    if (_resizeEdge != 0)
                    {
                        UpdateResize();
                        m.Result = nint.Zero;
                        return;
                    }
                    SetTitleHover(CaptionKindAt(MessagePoint(m.LParam)));
                    break;
            }

            base.WndProc(ref m);
        }

        internal void DrawTitleBar(Graphics g)
        {
            try
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;

                // Repaint from a clean surface every time. Without this the double
                // buffer keeps the previous frame and every hover re-draws the same
                // glyph over itself, which reads as a second icon. Clearing to
                // transparent (not to a colour) keeps the acrylic visible.
                g.Clear(Color.Transparent);

                var top = TitleTop;
                var iconSize = S(CaptionIconSize);
                var iconLeft = _windowInset.Left + S(CaptionIconLeft);
                var textLeft = iconLeft + iconSize + S(CaptionIconGap);
                try
                {
                    var icon = Icon ?? SystemIcons.Application;
                    UiNative.DrawIcon(g, icon,
                        new Rectangle(iconLeft, top + (TitleBarPx - iconSize) / 2, iconSize, iconSize));
                }
                catch { /* title text and buttons still render if the icon fails */ }

                var textWidth = Math.Max(S(40), ClientSize.Width - _windowInset.Horizontal - textLeft - CaptionStripWidth - S(8));
                UiTheme.DrawText(g, Text, UiTheme.CaptionFont,
                    new Rectangle(textLeft, top, textWidth, TitleBarPx),
                    UiTheme.Text, UiTheme.TextFlags | TextFormatFlags.Left);

                var maximized = WindowState == FormWindowState.Maximized;
                for (var slot = 0; slot < CaptionSlotCount; slot++)
                {
                    var kind = CaptionKindForSlot(slot);
                    var rect = CaptionSlotBounds(slot);
                    var hovered = kind == _titleHover;
                    if (hovered)
                    {
                        var hoverColor = kind == 2 ? Color.FromArgb(196, 43, 28) : UiTheme.CaptionHover;
                        using var hover = new SolidBrush(hoverColor);
                        g.FillRectangle(hover, rect);
                    }
                    var glyphColor = kind == 2 && hovered ? Color.White : UiTheme.Text;
                    DrawTitleGlyph(g, kind, rect, glyphColor, maximized);
                }
            }
            catch { }
        }

        // Segoe Fluent Icons is the font Windows 11 itself draws the caption
        // glyphs with; Segoe MDL2 Assets is the Windows 10 equivalent. Like all
        // text here it must be a pixel font built at the real DPI: a point font
        // would be rasterized with the frozen Graphics.DpiX and never grow after
        // a live scale switch. 6pt at 96 DPI is the 96-DPI design size.
        private static Font CaptionGlyphFont => LoadCaptionGlyphFont(UiTheme.FontDpi);

        private static Font LoadCaptionGlyphFont(int dpi)
        {
            const float points = 6f;
            foreach (var name in new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" })
            {
                try
                {
                    var font = new Font(name, points * dpi / 72f, FontStyle.Regular, GraphicsUnit.Pixel);
                    if (string.Equals(font.Name, name, StringComparison.OrdinalIgnoreCase))
                        return font;
                    font.Dispose();
                }
                catch { }
            }
            return new Font("Segoe UI", points * dpi / 72f, FontStyle.Regular, GraphicsUnit.Pixel);
        }

        private static void DrawTitleGlyph(Graphics g, int kind, Rectangle rect, Color color, bool maximized)
        {
            var glyph = kind switch
            {
                0 => "\uE921",                        // ChromeMinimize
                1 => maximized ? "\uE923" : "\uE922", // ChromeRestore / ChromeMaximize
                _ => "\uE8BB"                         // ChromeClose
            };
            // GDI+ anti-aliasing instead of ClearType: on an acrylic surface
            // ClearType has no opaque backdrop to work against and leaves red and
            // blue fringes that read as a doubled glyph.
            UiTheme.DrawText(g, glyph, CaptionGlyphFont, rect, color,
                UiTheme.TextFlags | TextFormatFlags.HorizontalCenter);
        }

        public void SetTitle(string title, string subtitle = "", string iconSvg = "")
        {
            Text = title;
            Invalidate(new Rectangle(0, TitleTop, ClientSize.Width, TitleBarPx));
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            // WM_NCMOUSELEAVE owns the caption hover now; a client leave also
            // fires when the cursor crosses into the non-client caption strip,
            // and clearing here would wipe the hover we just set.
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                Close();
                e.SuppressKeyPress = true;
            }
            base.OnKeyDown(e);
        }
    }

    private sealed class CustomDateRangeForm : AcrylicSettingsForm
    {
        private readonly DateRangeCalendar _calendar;
        private readonly UiLabel _selectionHint = new("", muted: true) { AutoSize = false };
        private readonly UiButton _apply = new("应用范围", UiIcons.Check);
        private readonly UiButton _cancel = new("取消", UiIcons.XCrossed) { Ghost = true };
        private Action? _footerLayout;

        public DateTimeOffset Start { get; private set; }
        public DateTimeOffset End { get; private set; }

        // Keep the icon instance alive for the whole dialog lifetime; WinForms
        // uses Form.Icon beyond construction (taskbar/Alt+Tab/title stripping).
        private readonly Icon _windowIcon = LoadExecutableIcon();

        public CustomDateRangeForm(DateTimeOffset? from, DateTimeOffset? to)
        {
            Icon = _windowIcon;

            var now = DateTimeOffset.Now;
            var initialStart = (from ?? now.AddDays(-6)).LocalDateTime.Date;
            var initialEnd = (to?.AddTicks(-1) ?? now).LocalDateTime.Date;
            if (initialEnd < initialStart)
                initialEnd = initialStart;

            Size = new Size(760, 500); // design size; device size comes from ApplyDesignBounds
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = true;
            MinimumSize = new Size(640, 420);
            DesignSize = new Size(760, 500);
            DesignMinimumSize = new Size(640, 420);
            // Real minimize/maximize boxes so Windows drives the native
            // transitions and offers snap layouts on the maximize button.
            MinimizeBox = true;
            MaximizeBox = true;
            SetTitle("自定义日期范围");

            _calendar = new DateRangeCalendar(initialStart, initialEnd);
            Controls.Add(_calendar);
            Controls.Add(_selectionHint);

            var footer = new UiPanel { Dock = DockStyle.Bottom, Height = 70 };
            var instructions = new UiLabel("统计范围以本地日期为准", muted: true) { AutoSize = false };
            footer.Controls.Add(instructions);
            footer.Controls.Add(_apply);
            footer.Controls.Add(_cancel);
            void LayoutFooter()
            {
                var y = (footer.ClientSize.Height - _apply.Height) / 2;
                _apply.Location = new Point(footer.ClientSize.Width - _apply.Width - S(22), y);
                _cancel.Location = new Point(_apply.Left - _cancel.Width - S(10), y);
                // A transparent label that overlaps a sibling erases what that
                // sibling painted, so keep the caption inside the free space to
                // the left of the buttons.
                instructions.Bounds = new Rectangle(S(22), y + S(6),
                    Math.Max(S(120), _cancel.Left - S(22) - S(16)), _apply.Height - S(12));
            }
            footer.Resize += (_, _) => { if (!AcrylicSettingsForm.IsScaling) LayoutFooter(); };
            _footerLayout = LayoutFooter;
            Controls.Add(footer);

            _apply.Click += (_, _) =>
            {
                DialogResult = DialogResult.OK;
                Close();
            };
            _cancel.Click += (_, _) =>
            {
                DialogResult = DialogResult.Cancel;
                Close();
            };
            _calendar.SelectionChanged += (_, _) => UpdateSelectionHint();

            Resize += (_, _) => { if (!AcrylicSettingsForm.IsScaling) LayoutContent(); };
            UpdateSelectionHint();
        }

        // Runs after the tree is scaled, so the offsets are computed once against
        // the final device metrics instead of being scaled a second time.
        protected override void OnDpiScaled()
        {
            Size = new Size(S(760), S(500));
            LayoutContent();
            _footerLayout?.Invoke();
        }

        private void LayoutContent()
        {
            // Keep the hint clear of the caption strip: the app icon and title
            // text live there, so a smaller offset would overlap both.
            _selectionHint.Bounds = new Rectangle(S(22), TitleStripHeight + S(6),
                Math.Max(S(180), ClientSize.Width - S(44)), S(24));
            var top = _selectionHint.Bottom + S(8);
            _calendar.Bounds = new Rectangle(S(14), top,
                Math.Max(S(200), ClientSize.Width - S(28)),
                Math.Max(S(100), ClientSize.Height - top - S(84)));
        }

        private void UpdateSelectionHint()
        {
            _selectionHint.Text = _calendar.StartDate is DateTime start && _calendar.EndDate is DateTime end
                ? $"已选：{start:yyyy-MM-dd}  —  {end:yyyy-MM-dd}"
                : _calendar.StartDate is DateTime pending
                    ? $"开始日期：{pending:yyyy-MM-dd}，请选择结束日期"
                    : "请选择开始日期";
            _apply.Enabled = _calendar.HasCompleteRange;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (DialogResult == DialogResult.OK && _calendar.HasCompleteRange)
            {
                Start = new DateTimeOffset(_calendar.StartDate!.Value.Date);
                End = new DateTimeOffset(_calendar.EndDate!.Value.Date.AddDays(1));
                if (Start >= End)
                {
                    e.Cancel = true;
                    return;
                }
            }
            base.OnFormClosing(e);
        }
    }

    private sealed class DateRangeCalendar : Control
    {
        private DateTime _firstMonth;
        private DateTime? _startDate;
        private DateTime? _endDate;
        private DateTime? _hoveredDate;
        private int _hoverArrow;

        public DateTime? StartDate => _startDate;
        public DateTime? EndDate => _endDate;
        public bool HasCompleteRange => _startDate.HasValue && _endDate.HasValue;
        public event EventHandler? SelectionChanged;

        public DateRangeCalendar(DateTime startDate, DateTime endDate)
        {
            _startDate = startDate.Date;
            _endDate = endDate.Date;
            _firstMonth = new DateTime(startDate.Year, startDate.Month, 1);
            DoubleBuffered = true;
            ResizeRedraw = true;
            MinimumSize = new Size(480, 260);
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor | ControlStyles.AllPaintingInWmPaint, true);
            BackColor = UiTheme.ControlBack;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var arrowSize = UiTheme.S(g, 34);
            var arrowTop = UiTheme.S(g, 8);
            var leftArrow = new Rectangle(UiTheme.S(g, 8), arrowTop, arrowSize, UiTheme.S(g, 30));
            var rightArrow = new Rectangle(Width - arrowSize - UiTheme.S(g, 8), arrowTop, arrowSize, UiTheme.S(g, 30));
            DrawArrow(g, leftArrow, UiIcons.ChevronLeft, _hoverArrow == -1);
            DrawArrow(g, rightArrow, UiIcons.ChevronRight, _hoverArrow == 1);

            var margin = UiTheme.S(g, 52);
            var gap = UiTheme.S(g, 22);
            var top = UiTheme.S(g, 46);
            var panelWidth = Math.Max(UiTheme.S(g, 220), (Width - margin * 2 - gap) / 2);
            var panelHeight = Math.Max(UiTheme.S(g, 200), Height - top - UiTheme.S(g, 4));
            DrawMonth(g, new Rectangle(margin, top, panelWidth, panelHeight), _firstMonth);
            DrawMonth(g, new Rectangle(margin + panelWidth + gap, top, panelWidth, panelHeight), _firstMonth.AddMonths(1));
        }

        private void DrawArrow(Graphics g, Rectangle bounds, string svg, bool hot)
        {
            if (hot)
            {
                using var hover = new SolidBrush(UiTheme.Hover);
                FillRoundedRectangle(g, hover, bounds, UiTheme.RadiusSmall);
            }
            using var pen = new Pen(UiTheme.BorderStrong, Math.Max(1f, UiTheme.FontDpi / 96f));
            DrawRoundedRectangle(g, pen, bounds, UiTheme.RadiusSmall);
            UiTheme.DrawIcon(g, svg, UiTheme.Text, bounds, 14);
        }

        private void DrawMonth(Graphics g, Rectangle bounds, DateTime month)
        {
            using var borderPen = new Pen(UiTheme.Border, Math.Max(1f, UiTheme.FontDpi / 96f));
            DrawRoundedRectangle(g, borderPen, bounds, UiTheme.RadiusCard);
            UiTheme.DrawText(g, month.ToString("yyyy年M月", CultureInfo.CurrentCulture), UiTheme.FontMedium,
                new Rectangle(bounds.Left + UiTheme.S(g, 8), bounds.Top + UiTheme.S(g, 10),
                    bounds.Width - UiTheme.S(g, 16), UiTheme.S(g, 28)),
                UiTheme.Text, UiTheme.TextFlags | TextFormatFlags.HorizontalCenter);

            var gridLeft = bounds.Left + UiTheme.S(g, 10);
            var gridWidth = bounds.Width - UiTheme.S(g, 20);
            var cellWidth = gridWidth / 7f;
            var weekTop = bounds.Top + UiTheme.S(g, 46);
            var weekdays = new[] { "日", "一", "二", "三", "四", "五", "六" };
            for (var i = 0; i < weekdays.Length; i++)
            {
                var cell = new Rectangle((int)(gridLeft + i * cellWidth), weekTop,
                    (int)Math.Ceiling(cellWidth), UiTheme.S(g, 24));
                UiTheme.DrawText(g, weekdays[i], UiTheme.FontCaption, cell, UiTheme.Text,
                    UiTheme.TextFlags | TextFormatFlags.HorizontalCenter);
            }

            var daysTop = weekTop + UiTheme.S(g, 28);
            var rowHeight = Math.Max(UiTheme.S(g, 30),
                (bounds.Bottom - daysTop - UiTheme.S(g, 10)) / 6);
            var marker = UiTheme.S(g, 30);
            var daysInMonth = DateTime.DaysInMonth(month.Year, month.Month);
            var offset = (int)month.DayOfWeek;
            for (var day = 1; day <= daysInMonth; day++)
            {
                var index = offset + day - 1;
                var cell = new Rectangle(
                    (int)(gridLeft + (index % 7) * cellWidth),
                    daysTop + (index / 7) * rowHeight,
                    (int)Math.Ceiling(cellWidth),
                    rowHeight);
                var date = new DateTime(month.Year, month.Month, day);
                var selected = _startDate is DateTime start &&
                               (_endDate is DateTime end ? date >= start && date <= end : date == start);
                var endpoint = date == _startDate || date == _endDate;
                if (selected)
                {
                    var shape = endpoint
                        ? new Rectangle(cell.Left + (cell.Width - marker) / 2, cell.Top + (cell.Height - marker) / 2, marker, marker)
                        : new Rectangle(cell.Left + UiTheme.S(g, 2), cell.Top + UiTheme.S(g, 4),
                            cell.Width - UiTheme.S(g, 4), cell.Height - UiTheme.S(g, 8));
                    using var fill = new SolidBrush(endpoint ? UiTheme.Accent : UiTheme.AccentSoft);
                    if (endpoint) g.FillEllipse(fill, shape);
                    else FillRoundedRectangle(g, fill, shape, UiTheme.RadiusSmall);
                }
                else if (_hoveredDate == date)
                {
                    var hover = new Rectangle(cell.Left + (cell.Width - marker) / 2,
                        cell.Top + (cell.Height - marker) / 2, marker, marker);
                    using var fill = new SolidBrush(UiTheme.Hover);
                    g.FillEllipse(fill, hover);
                }

                var color = endpoint ? UiTheme.InverseText : UiTheme.Text;
                UiTheme.DrawText(g, day.ToString(CultureInfo.InvariantCulture), UiTheme.Font, cell, color,
                    UiTheme.TextFlags | TextFormatFlags.HorizontalCenter);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var arrowBand = UiTheme.Scale(44, this);
            var arrowWidth = UiTheme.Scale(46, this);
            var arrow = e.Y < arrowBand ? e.X < arrowWidth ? -1 : e.X > Width - arrowWidth ? 1 : 0 : 0;
            var hitDate = HitDate(e.Location);
            if (arrow != _hoverArrow || hitDate != _hoveredDate)
            {
                _hoverArrow = arrow;
                _hoveredDate = hitDate;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hoveredDate = null;
            _hoverArrow = 0;
            Invalidate();
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button != MouseButtons.Left) return;
            var arrowBand = UiTheme.Scale(44, this);
            var arrowWidth = UiTheme.Scale(46, this);
            if (e.Y < arrowBand && e.X < arrowWidth)
            {
                _firstMonth = _firstMonth.AddMonths(-1);
                Invalidate();
                return;
            }
            if (e.Y < arrowBand && e.X > Width - arrowWidth)
            {
                _firstMonth = _firstMonth.AddMonths(1);
                Invalidate();
                return;
            }
            if (HitDate(e.Location) is not DateTime date) return;

            if (!_startDate.HasValue || _endDate.HasValue)
            {
                _startDate = date;
                _endDate = null;
            }
            else if (date < _startDate.Value)
                _startDate = date;
            else
                _endDate = date;

            SelectionChanged?.Invoke(this, EventArgs.Empty);
            Invalidate();
        }

        private DateTime? HitDate(Point point)
        {
            var margin = UiTheme.Scale(52, this);
            var gap = UiTheme.Scale(22, this);
            var top = UiTheme.Scale(46, this);
            var panelWidth = Math.Max(UiTheme.Scale(220, this), (Width - margin * 2 - gap) / 2);
            var panelHeight = Math.Max(UiTheme.Scale(200, this), Height - top - UiTheme.Scale(4, this));
            var panels = new[]
            {
                (Bounds: new Rectangle(margin, top, panelWidth, panelHeight), Month: _firstMonth),
                (Bounds: new Rectangle(margin + panelWidth + gap, top, panelWidth, panelHeight), Month: _firstMonth.AddMonths(1))
            };
            foreach (var panel in panels)
            {
                if (!panel.Bounds.Contains(point)) continue;
                var gridLeft = panel.Bounds.Left + UiTheme.Scale(10, this);
                var gridWidth = panel.Bounds.Width - UiTheme.Scale(20, this);
                var cellWidth = gridWidth / 7f;
                var daysTop = panel.Bounds.Top + top + UiTheme.Scale(28, this);
                var rowHeight = Math.Max(UiTheme.Scale(30, this),
                    (panel.Bounds.Bottom - daysTop - UiTheme.Scale(10, this)) / 6);
                if (point.Y < daysTop) return null;
                var column = (int)((point.X - gridLeft) / cellWidth);
                var row = (point.Y - daysTop) / rowHeight;
                if (column is < 0 or > 6 || row is < 0 or > 5) return null;
                var day = row * 7 + column - (int)panel.Month.DayOfWeek + 1;
                return day >= 1 && day <= DateTime.DaysInMonth(panel.Month.Year, panel.Month.Month)
                    ? new DateTime(panel.Month.Year, panel.Month.Month, day)
                    : null;
            }
            return null;
        }
    }

    private sealed class UsageChartControl : Control
    {
        private List<AppUsageSummary> _items = new();

        public UsageChartControl()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
            SetStyle(ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor | ControlStyles.AllPaintingInWmPaint, true);
            BackColor = UiTheme.ControlBack;
        }

        public void SetData(IEnumerable<AppUsageSummary> items)
        {
            _items = items.OrderByDescending(x => x.DurationSeconds).ToList();
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;

            var topItems = _items.Where(x => x.DurationSeconds > 0).Take(12).ToList();
            var totalSeconds = _items.Sum(x => x.DurationSeconds);
            UiTheme.DrawIcon(g, UiIcons.Chart, UiTheme.Accent,
                new Rectangle(UiTheme.S(g, 18), UiTheme.S(g, 15), UiTheme.S(g, 20), UiTheme.S(g, 20)), 17);
            UiTheme.DrawText(g, "应用时长排行", UiTheme.FontMedium,
                new Rectangle(UiTheme.S(g, 48), UiTheme.S(g, 12), Math.Max(UiTheme.S(g, 180), Width / 2), UiTheme.S(g, 26)),
                UiTheme.Text, UiTheme.TextFlags | TextFormatFlags.Left);
            UiTheme.DrawText(g, $"当前筛选 · 总时长 {FormatDuration(totalSeconds)}",
                UiTheme.FontCaption,
                new Rectangle(UiTheme.S(g, 48), UiTheme.S(g, 38), Math.Max(1, Width - UiTheme.S(g, 60)), UiTheme.S(g, 20)),
                UiTheme.Muted, UiTheme.TextFlags | TextFormatFlags.Left);

            if (topItems.Count == 0)
            {
                UiTheme.DrawText(g, "所选时间范围内暂无可视化时长数据", UiTheme.Font, ClientRectangle,
                    UiTheme.Muted, UiTheme.TextFlags | TextFormatFlags.HorizontalCenter);
                return;
            }

            var labelWidth = Math.Clamp((int)(Width * 0.34), UiTheme.S(g, 140), UiTheme.S(g, 250));
            var valueWidth = UiTheme.S(g, 92);
            var chartLeft = UiTheme.S(g, 20) + labelWidth;
            var chartWidth = Math.Max(UiTheme.S(g, 40), Width - chartLeft - valueWidth - UiTheme.S(g, 28));
            var firstY = UiTheme.S(g, 72);
            var rowHeight = Math.Max(UiTheme.S(g, 36),
                Math.Min(UiTheme.S(g, 56), (Height - firstY - UiTheme.S(g, 18)) / topItems.Count));
            var maxSeconds = Math.Max(1L, topItems.Max(x => x.DurationSeconds));
            using var gridPen = new Pen(UiTheme.Border, Math.Max(1f, UiTheme.FontDpi / 96f));
            for (var tick = 0; tick <= 4; tick++)
            {
                var x = chartLeft + chartWidth * tick / 4;
                g.DrawLine(gridPen, x, firstY - UiTheme.S(g, 4), x,
                    firstY + rowHeight * topItems.Count - UiTheme.S(g, 4));
            }

            var barHeight = UiTheme.S(g, 12);
            for (var i = 0; i < topItems.Count; i++)
            {
                var item = topItems[i];
                var y = firstY + i * rowHeight;
                UiTheme.DrawText(g, item.AppName, UiTheme.Font,
                    new Rectangle(UiTheme.S(g, 20), y, labelWidth - UiTheme.S(g, 12), UiTheme.S(g, 22)),
                    UiTheme.Text, UiTheme.TextFlags | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
                UiTheme.DrawText(g, item.Category, UiTheme.FontCaption,
                    new Rectangle(UiTheme.S(g, 20), y + UiTheme.S(g, 20), labelWidth - UiTheme.S(g, 12), UiTheme.S(g, 18)),
                    UiTheme.Muted, UiTheme.TextFlags | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);

                var track = new Rectangle(chartLeft, y + Math.Max(UiTheme.S(g, 7), (rowHeight - barHeight) / 2),
                    chartWidth, barHeight);
                var fraction = Math.Clamp(item.DurationSeconds / (double)maxSeconds, 0, 1);
                var bar = new Rectangle(track.Left, track.Top,
                    Math.Max(UiTheme.S(g, 4), (int)(track.Width * fraction)), track.Height);
                using var barBrush = new SolidBrush(GetCategoryColor(i));
                FillRoundedRectangle(g, barBrush, bar, UiTheme.S(g, 6));

                UiTheme.DrawText(g, FormatDuration(item.DurationSeconds), UiTheme.Font,
                    new Rectangle(chartLeft + chartWidth + UiTheme.S(g, 10), y, valueWidth, rowHeight),
                    UiTheme.Text, UiTheme.TextFlags | TextFormatFlags.Right);
            }
        }

        private Color GetCategoryColor(int index) => UiTheme.ChartColors[index % UiTheme.ChartColors.Length];
    }
    /// <summary>Line icons copied from apps-sdk-icons/svg, rasterized at runtime with Svg.NET.</summary>
    private static class UiIcons
    {
        public const string Check = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor"" > <path fill-rule=""evenodd"" d=""M18.063 5.674a1 1 0 0 1 .263 1.39l-7.5 11a1 1 0 0 1-1.533.143l-4.5-4.5a1 1 0 1 1 1.414-1.414l3.647 3.647 6.82-10.003a1 1 0 0 1 1.39-.263Z"" clip-rule=""evenodd"" /> </svg>";
        public const string ChevronDown = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor"" > <path fill-rule=""evenodd"" d=""M4.293 8.293a1 1 0 0 1 1.414 0L12 14.586l6.293-6.293a1 1 0 1 1 1.414 1.414l-7 7a1 1 0 0 1-1.414 0l-7-7a1 1 0 0 1 0-1.414Z"" clip-rule=""evenodd"" /> </svg>";
        public const string ChevronUp = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor"" > <path fill-rule=""evenodd"" d=""M12 8a1 1 0 0 1 .707.293l7 7a1 1 0 0 1-1.414 1.414L12 10.414l-6.293 6.293a1 1 0 0 1-1.414-1.414l7-7A1 1 0 0 1 12 8Z"" clip-rule=""evenodd"" /> </svg>";
        public const string ChevronLeft = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor"" > <path fill-rule=""evenodd"" d=""M15.707 4.293a1 1 0 0 1 0 1.414L9.414 12l6.293 6.293a1 1 0 0 1-1.414 1.414l-7-7a1 1 0 0 1 0-1.414l7-7a1 1 0 0 1 1.414 0Z"" clip-rule=""evenodd"" /> </svg>";
        public const string ChevronRight = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor"" > <path fill-rule=""evenodd"" d=""M8.293 4.293a1 1 0 0 1 1.414 0l7 7a1 1 0 0 1 0 1.414l-7 7a1 1 0 0 1-1.414-1.414L14.586 12 8.293 5.707a1 1 0 0 1 0-1.414Z"" clip-rule=""evenodd"" /> </svg>";
        public const string Plus = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor"" > <path fill-rule=""evenodd"" d=""M12 5a1 1 0 0 1 1 1v5h5a1 1 0 1 1 0 2h-5v5a1 1 0 1 1-2 0v-5H6a1 1 0 1 1 0-2h5V6a1 1 0 0 1 1-1Z"" clip-rule=""evenodd"" /> </svg>";
        public const string Trash = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor"" > <path fill-rule=""evenodd"" clip-rule=""evenodd"" d=""M10.5555 4C10.099 4 9.70052 4.30906 9.58693 4.75114L9.29382 5.8919H14.715L14.4219 4.75114C14.3083 4.30906 13.9098 4 13.4533 4H10.5555ZM16.7799 5.8919L16.3589 4.25342C16.0182 2.92719 14.8226 2 13.4533 2H10.5555C9.18616 2 7.99062 2.92719 7.64985 4.25342L7.22886 5.8919H4C3.44772 5.8919 3 6.33961 3 6.8919C3 7.44418 3.44772 7.8919 4 7.8919H4.10069L5.31544 19.3172C5.47763 20.8427 6.76455 22 8.29863 22H15.7014C17.2354 22 18.5224 20.8427 18.6846 19.3172L19.8993 7.8919H20C20.5523 7.8919 21 7.44418 21 6.8919C21 6.33961 20.5523 5.8919 20 5.8919H16.7799ZM17.888 7.8919H6.11196L7.30423 19.1057C7.3583 19.6142 7.78727 20 8.29863 20H15.7014C16.2127 20 16.6417 19.6142 16.6958 19.1057L17.888 7.8919ZM10 10C10.5523 10 11 10.4477 11 11V16C11 16.5523 10.5523 17 10 17C9.44772 17 9 16.5523 9 16V11C9 10.4477 9.44772 10 10 10ZM14 10C14.5523 10 15 10.4477 15 11V16C15 16.5523 14.5523 17 14 17C13.4477 17 13 16.5523 13 16V11C13 10.4477 13.4477 10 14 10Z"" /> </svg>";
        public const string Filter = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor"" > <path d=""M3 6C3 4.34315 4.34315 3 6 3H18C19.6569 3 21 4.34315 21 6V7.11526C21 7.96049 20.6434 8.76651 20.018 9.33508L15.8273 13.1448C15.6189 13.3343 15.5 13.603 15.5 13.8847V19.882C15.5 21.3687 13.9354 22.3357 12.6056 21.6708L9.60557 20.1708C8.92801 19.832 8.5 19.1395 8.5 18.382V13.8847C8.5 13.603 8.38115 13.3343 8.17267 13.1448L3.98198 9.33508C3.35656 8.76651 3 7.96049 3 7.11526V6ZM6 5C5.44772 5 5 5.44772 5 6V7.11526C5 7.397 5.11885 7.66568 5.32733 7.8552L9.51802 11.6649C10.1434 12.2335 10.5 13.0395 10.5 13.8847V18.382L13.5 19.882V13.8847C13.5 13.0395 13.8566 12.2335 14.482 11.6649L18.6727 7.8552C18.8811 7.66568 19 7.39701 19 7.11526V6C19 5.44772 18.5523 5 18 5H6Z"" fill=""currentColor"" /> </svg>";
        public const string ArrowRotateCcw = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor"" > <path d=""M4.47192 2.5C5.02421 2.5 5.47192 2.94772 5.47192 3.5V5.07196C7.17065 3.47759 9.45675 2.5 11.9719 2.5C17.2186 2.5 21.4719 6.75329 21.4719 12C21.4719 17.2467 17.2186 21.5 11.9719 21.5C7.10262 21.5 3.0902 17.8375 2.53692 13.1164C2.47264 12.5679 2.8652 12.0711 3.41373 12.0068C3.96226 11.9425 4.45904 12.3351 4.52333 12.8836C4.95991 16.6089 8.12901 19.5 11.9719 19.5C16.1141 19.5 19.4719 16.1421 19.4719 12C19.4719 7.85786 16.1141 4.5 11.9719 4.5C9.75153 4.5 7.75552 5.46469 6.38146 7H9.00003C9.55232 7 10 7.44772 10 8C10 8.55228 9.55232 9 9.00003 9H4.47192C3.93256 9 3.49293 8.57299 3.47265 8.03859C3.47175 8.01771 3.47151 7.99677 3.47192 7.9758V3.5C3.47192 2.94772 3.91964 2.5 4.47192 2.5Z"" fill=""currentColor"" /> </svg>";
        public const string ArrowDown = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor"" > <path fill-rule=""evenodd"" d=""M12.707 18.707a1 1 0 0 1-1.414 0l-5-5a1 1 0 1 1 1.414-1.414L11 15.586V6a1 1 0 1 1 2 0v9.586l3.293-3.293a1 1 0 0 1 1.414 1.414l-5 5Z"" clip-rule=""evenodd"" /> </svg>";
        public const string Eye = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor"" > <path d=""M5.91456 7.59106C4.34202 9.04124 3.28878 10.7415 2.77064 11.6971C2.66597 11.8902 2.66597 12.1098 2.77064 12.3029C3.28878 13.2585 4.34202 14.9588 5.91456 16.4089C7.48207 17.8545 9.50584 19 12.0001 19C14.4944 19 16.5182 17.8545 18.0857 16.4089C19.6582 14.9588 20.7114 13.2585 21.2296 12.3029C21.3343 12.1098 21.3343 11.8902 21.2296 11.6971C20.7114 10.7415 19.6582 9.04124 18.0857 7.59105C16.5182 6.1455 14.4944 5 12.0001 5C9.50584 5 7.48207 6.1455 5.91456 7.59106ZM4.5587 6.1208C6.36071 4.45899 8.84593 3 12.0001 3C15.1543 3 17.6395 4.45899 19.4415 6.1208C21.2385 7.77798 22.4153 9.68799 22.9878 10.7438C23.4149 11.5315 23.4149 12.4685 22.9878 13.2562C22.4153 14.312 21.2385 16.222 19.4415 17.8792C17.6395 19.541 15.1543 21 12.0001 21C8.84593 21 6.36071 19.541 4.5587 17.8792C2.76171 16.222 1.5849 14.312 1.01244 13.2562C0.585372 12.4685 0.585371 11.5315 1.01244 10.7438C1.5849 9.688 2.76171 7.77798 4.5587 6.1208ZM12.0001 9.5C10.6194 9.5 9.50011 10.6193 9.50011 12C9.50011 13.3807 10.6194 14.5 12.0001 14.5C13.3808 14.5 14.5001 13.3807 14.5001 12C14.5001 10.6193 13.3808 9.5 12.0001 9.5ZM7.50011 12C7.50011 9.51472 9.51483 7.5 12.0001 7.5C14.4854 7.5 16.5001 9.51472 16.5001 12C16.5001 14.4853 14.4854 16.5 12.0001 16.5C9.51483 16.5 7.50011 14.4853 7.50011 12Z"" fill=""currentColor"" /> </svg>";
        public const string EyeOff = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor"" > <path fill-rule=""evenodd"" clip-rule=""evenodd"" d=""M2.29285 2.29289C2.68337 1.90237 3.31654 1.90237 3.70706 2.29289L21.7071 20.2929C22.0976 20.6834 22.0976 21.3166 21.7071 21.7071C21.3165 22.0976 20.6834 22.0976 20.2928 21.7071L17.7784 19.1927C16.2039 20.2404 14.274 21 12 21C8.84578 21 6.36056 19.541 4.55854 17.8792C2.76156 16.222 1.58474 14.312 1.01229 13.2562C0.585014 12.4681 0.585717 11.5305 1.01263 10.7432C1.59034 9.67778 2.79199 7.72646 4.63582 6.05008L2.29285 3.70711C1.90232 3.31658 1.90232 2.68342 2.29285 2.29289ZM6.05186 7.46612C4.40718 8.93862 3.30712 10.7074 2.77079 11.6965C2.66592 11.8899 2.66602 12.1102 2.77049 12.3029C3.28862 13.2585 4.34187 14.9588 5.9144 16.4089C7.48191 17.8545 9.50568 19 12 19C13.6494 19 15.0899 18.5001 16.3303 17.7445L14.396 15.8102C12.6574 16.9057 10.3323 16.6963 8.81797 15.182C7.30363 13.6676 7.09422 11.3425 8.18971 9.60397L6.05186 7.46612ZM9.67217 11.0864L12.9135 14.3278C12.0164 14.6793 10.9571 14.4927 10.2322 13.7678C9.50728 13.0429 9.32061 11.9836 9.67217 11.0864Z"" fill=""currentColor"" /> <path d=""M10.2233 5.19987C10.7835 5.07151 11.3752 5 12 5C14.4942 5 16.518 6.1455 18.0855 7.59105C19.6581 9.04124 20.7113 10.7415 21.2294 11.6971C21.3334 11.8889 21.3338 12.1105 21.2284 12.3047C20.9449 12.8276 20.496 13.5829 19.8836 14.4005C19.5525 14.8426 19.6425 15.4693 20.0845 15.8004C20.5265 16.1315 21.1533 16.0415 21.4844 15.5995C22.1677 14.6872 22.6678 13.8459 22.9865 13.2582C23.4131 12.4717 23.4154 11.5327 22.9876 10.7438C22.4152 9.68799 21.2384 7.77798 19.4414 6.1208C17.6394 4.45899 15.1541 3 12 3C11.221 3 10.4794 3.08934 9.77657 3.25041C9.23825 3.37379 8.90186 3.9102 9.02523 4.44853C9.1486 4.98686 9.68502 5.32325 10.2233 5.19987Z"" fill=""currentColor"" /> </svg>";
        public const string Calendar = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor"" > <path d=""M19 11H5v7l.005.102A1 1 0 0 0 6 19h12a1 1 0 0 0 1-1v-7Zm0-4a1 1 0 0 0-1-1H6a1 1 0 0 0-1 1v2h14V7Zm2 11a3 3 0 0 1-3 3H6a3 3 0 0 1-2.996-2.846L3 18V7a3 3 0 0 1 3-3h1V3a1 1 0 0 1 2 0v1h6V3a1 1 0 1 1 2 0v1h1a3 3 0 0 1 3 3v11Z"" /> </svg>";
        public const string Settings = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor"" > <path fill-rule=""evenodd"" d=""M11.568 3.5a1 1 0 0 0-.863.494l-.811 1.381A3.001 3.001 0 0 1 7.33 6.856l-1.596.013a1 1 0 0 0-.858.501l-.439.761a1 1 0 0 0-.004.992l.792 1.4a3 3 0 0 1 0 2.954l-.792 1.4a1 1 0 0 0 .004.992l.439.76a1 1 0 0 0 .858.502l1.596.013a3 3 0 0 1 2.564 1.48l.811 1.382a1 1 0 0 0 .863.494h.87a1 1 0 0 0 .862-.494l.812-1.381a3.001 3.001 0 0 1 2.563-1.481l1.596-.013a1 1 0 0 0 .86-.501l.438-.761a1 1 0 0 0 .004-.992l-.793-1.4a3 3 0 0 1 0-2.954l.793-1.4a1 1 0 0 0-.004-.992l-.439-.76a1 1 0 0 0-.858-.502l-1.597-.013a3 3 0 0 1-2.563-1.48L13.3 3.993a1 1 0 0 0-.862-.494h-.87ZM8.98 2.981A3.001 3.001 0 0 1 11.568 1.5h.87c1.064 0 2.049.564 2.588 1.481l.811 1.382a1 1 0 0 0 .855.494l1.596.013a3 3 0 0 1 2.575 1.502l.44.76a3 3 0 0 1 .011 2.975l-.792 1.4a1 1 0 0 0 0 .985l.792 1.401a3 3 0 0 1-.012 2.974l-.439.761a3.001 3.001 0 0 1-2.575 1.503l-1.597.012a1 1 0 0 0-.854.494l-.811 1.382a3.001 3.001 0 0 1-2.588 1.481h-.87a3.001 3.001 0 0 1-2.588-1.481l-.811-1.382a1 1 0 0 0-.855-.494l-1.596-.012a3.001 3.001 0 0 1-2.576-1.503l-.438-.76a3 3 0 0 1-.013-2.975l.793-1.4a1 1 0 0 0 0-.985l-.793-1.4a3 3 0 0 1 .013-2.975l.438-.761A3.001 3.001 0 0 1 5.718 4.87l1.596-.013a1 1 0 0 0 .855-.494l.81-1.382Z"" clip-rule=""evenodd"" /> <path fill-rule=""evenodd"" d=""M12.003 10.5a1.5 1.5 0 1 0 0 3 1.5 1.5 0 0 0 0-3ZM8.502 12a3.5 3.5 0 1 1 7 .001 3.5 3.5 0 0 1-7-.001Z"" clip-rule=""evenodd"" /> </svg>";
        public const string InfoCircle = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor"" > <path d=""M13 12C13 11.4477 12.5523 11 12 11C11.4477 11 11 11.4477 11 12V16C11 16.5523 11.4477 17 12 17C12.5523 17 13 16.5523 13 16V12Z"" fill=""currentColor"" /> <path d=""M12 2C6.47715 2 2 6.47715 2 12C2 17.5228 6.47715 22 12 22C17.5228 22 22 17.5228 22 12C22 6.47715 17.5228 2 12 2ZM4 12C4 7.58172 7.58172 4 12 4C16.4183 4 20 7.58172 20 12C20 16.4183 16.4183 20 12 20C7.58172 20 4 16.4183 4 12Z"" fill=""currentColor"" /> <path d=""M12 9.30005C12.6351 9.30005 13.15 8.78518 13.15 8.15005C13.15 7.51492 12.6351 7.00005 12 7.00005C11.3649 7.00005 10.85 7.51492 10.85 8.15005C10.85 8.78518 11.3649 9.30005 12 9.30005Z"" fill=""currentColor"" /> </svg>";
        public const string Warning = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor"" > <path d=""M10.42 2.006a4 4 0 0 1 3.159 0c.674.29 1.188.822 1.667 1.456.474.627 1 1.473 1.653 2.523l3.542 5.696c.72 1.16 1.3 2.09 1.682 2.854.384.766.654 1.517.59 2.292a4 4 0 0 1-1.604 2.886c-.625.463-1.405.63-2.258.709-.85.078-1.945.078-3.311.078H8.46c-1.366 0-2.46 0-3.31-.078-.854-.078-1.634-.246-2.26-.71a4 4 0 0 1-1.603-2.885c-.064-.775.206-1.526.59-2.292.383-.764.961-1.694 1.682-2.854l3.542-5.696c.653-1.05 1.18-1.896 1.653-2.523.48-.634.993-1.166 1.667-1.456Zm2.37 1.838a2 2 0 0 0-1.58 0c-.192.083-.448.28-.86.825-.413.544-.891 1.312-1.577 2.415l-3.488 5.61c-.755 1.214-1.283 2.066-1.62 2.737-.34.678-.402 1.02-.385 1.232a2 2 0 0 0 .802 1.443c.171.127.494.255 1.25.324.748.069 1.75.07 3.18.07h6.976c1.43 0 2.432-.001 3.18-.07.756-.069 1.079-.197 1.25-.324a2 2 0 0 0 .802-1.443c.017-.212-.045-.554-.385-1.232-.337-.671-.865-1.523-1.62-2.737l-3.488-5.61c-.686-1.103-1.164-1.87-1.576-2.415-.413-.546-.67-.742-.861-.825"" /> <path d=""M12 7.5a1 1 0 0 1 1 1v3a1 1 0 1 1-2 0v-3a1 1 0 0 1 1-1M10.851 15a1.15 1.15 0 1 1 2.3 0 1.15 1.15 0 0 1-2.3 0"" /> </svg>";
        public const string XCrossed = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor"" > <path d=""M5.63603 5.63603C6.02656 5.24551 6.65972 5.24551 7.05025 5.63603L12 10.5858L16.9497 5.63603C17.3403 5.24551 17.9734 5.24551 18.364 5.63603C18.7545 6.02656 18.7545 6.65972 18.364 7.05025L13.4142 12L18.364 16.9497C18.7545 17.3403 18.7545 17.9734 18.364 18.364C17.9734 18.7545 17.3403 18.7545 16.9497 18.364L12 13.4142L7.05025 18.364C6.65972 18.7545 6.02656 18.7545 5.63603 18.364C5.24551 17.9734 5.24551 17.3403 5.63603 16.9497L10.5858 12L5.63603 7.05025C5.24551 6.65972 5.24551 6.02656 5.63603 5.63603Z"" fill=""currentColor"" /> </svg>";
        public const string CloseBold = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor"" > <path fill-rule=""evenodd"" clip-rule=""evenodd"" d=""M5.83071 5.83077C6.33839 5.32309 7.16151 5.32309 7.66919 5.83077L12 10.1615L16.3307 5.83077C16.8384 5.32309 17.6615 5.32309 18.1692 5.83077C18.6769 6.33845 18.6769 7.16157 18.1692 7.66925L13.8384 12L18.1692 16.3308C18.6769 16.8385 18.6769 17.6616 18.1692 18.1693C17.6615 18.6769 16.8384 18.6769 16.3307 18.1693L12 13.8385L7.66919 18.1693C7.16151 18.6769 6.33839 18.6769 5.83071 18.1693C5.32303 17.6616 5.32303 16.8385 5.83071 16.3308L10.1615 12L5.83071 7.66925C5.32303 7.16157 5.32303 6.33845 5.83071 5.83077Z"" fill=""currentColor"" /> </svg>";
        public const string Key = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor"" > <path fill-rule=""evenodd"" clip-rule=""evenodd"" d=""M15 4C12.2386 4 10 6.23858 10 9C10 9.50683 10.0751 9.99431 10.2141 10.4529C10.3211 10.8059 10.225 11.1892 9.96418 11.45L5.14645 16.2678C5.05268 16.3615 5 16.4887 5 16.6213V19H7.37868C7.51129 19 7.63847 18.9473 7.73223 18.8536L8.5 18.0858V16.5C8.5 15.9477 8.94772 15.5 9.5 15.5H11.0858L12.55 14.0358C12.8108 13.775 13.1941 13.6789 13.5471 13.7859C14.0057 13.9249 14.4932 14 15 14C17.7614 14 20 11.7614 20 9C20 6.23858 17.7614 4 15 4ZM8 9C8 5.13401 11.134 2 15 2C18.866 2 22 5.13401 22 9C22 12.866 18.866 16 15 16C14.508 16 14.0269 15.9491 13.5622 15.852L12.2071 17.2071C12.0196 17.3946 11.7652 17.5 11.5 17.5H10.5V18.5C10.5 18.7652 10.3946 19.0196 10.2071 19.2071L9.14645 20.2678C8.67761 20.7366 8.04172 21 7.37868 21H4C3.44772 21 3 20.5523 3 20V16.6213C3 15.9583 3.26339 15.3224 3.73223 14.8536L8.14801 10.4378C8.05092 9.97307 8 9.49204 8 9Z"" /> <path d=""M17.75 8C17.75 8.9665 16.9665 9.75 16 9.75C15.0335 9.75 14.25 8.9665 14.25 8C14.25 7.0335 15.0335 6.25 16 6.25C16.9665 6.25 17.75 7.0335 17.75 8Z"" /> </svg>";
        public const string Globe = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor"" > <path fill-rule=""evenodd"" clip-rule=""evenodd"" d=""M2 12C2 6.47715 6.47715 2 12 2C17.5228 2 22 6.47715 22 12C22 17.5228 17.5228 22 12 22C6.47715 22 2 17.5228 2 12ZM11.9851 4.00291C11.9744 4.00615 11.953 4.01416 11.921 4.03356C11.7908 4.11248 11.5742 4.32444 11.325 4.77696C11.0839 5.21453 10.8521 5.8046 10.6514 6.53263C10.3148 7.75315 10.0844 9.29169 10.019 11H13.981C13.9156 9.29169 13.6852 7.75315 13.3486 6.53263C13.1479 5.8046 12.9161 5.21453 12.675 4.77696C12.4258 4.32444 12.2092 4.11248 12.079 4.03356C12.047 4.01416 12.0256 4.00615 12.0149 4.00291C12.0067 4.00046 12.001 4.00006 11.9996 4C11.9982 4.00006 11.9933 4.00046 11.9851 4.00291ZM8.01766 11C8.08396 9.13314 8.33431 7.41167 8.72334 6.00094C8.87366 5.45584 9.04762 4.94639 9.24523 4.48694C6.48462 5.49946 4.43722 7.9901 4.06189 11H8.01766ZM4.06189 13H8.01766C8.09487 15.1737 8.42177 17.1555 8.93 18.6802C9.02641 18.9694 9.13134 19.2483 9.24522 19.5131C6.48461 18.5005 4.43722 16.0099 4.06189 13ZM10.019 13C10.0955 14.9972 10.3973 16.7574 10.8274 18.0477C11.0794 18.8038 11.3575 19.3436 11.6177 19.6737C11.7455 19.8359 11.8494 19.9225 11.9186 19.9649C11.9515 19.9852 11.9736 19.9935 11.9847 19.9969C11.9948 20 11.9999 20 11.9999 20C11.9999 20 12.0049 20.0001 12.0153 19.9969C12.0264 19.9935 12.0485 19.9852 12.0814 19.9649C12.1506 19.9225 12.2545 19.8359 12.3823 19.6737C12.6425 19.3436 12.9206 18.8038 13.1726 18.0477C13.6027 16.7574 13.9045 14.9972 13.981 13H10.019ZM15.9823 13C15.9051 15.1737 15.5782 17.1555 15.07 18.6802C14.9736 18.9694 14.8687 19.2483 14.7548 19.5131C17.5154 18.5005 19.5628 16.0099 19.9381 13H15.9823ZM19.9381 11C19.5628 7.99009 17.5154 5.49946 14.7548 4.48694C14.9524 4.94639 15.1263 5.45584 15.2767 6.00094C15.6657 7.41167 15.916 9.13314 15.9823 11H19.9381Z"" /> </svg>";
        public const string Chart = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor"" > <path d=""M11.33 5h1.33a1 1 0 0 1 1 1v13h-3.33V6a1 1 0 0 1 1-1Zm4.33 14V9H18a1 1 0 0 1 1 1v8a1 1 0 0 1-1 1h-2.34Zm0-12V6a3 3 0 0 0-3-3h-1.33a3 3 0 0 0-3 3v5H6a3 3 0 0 0-3 3v4a3 3 0 0 0 3 3h12a3 3 0 0 0 3-3v-8a3 3 0 0 0-3-3h-2.34Zm-7.33 6v6H6a1 1 0 0 1-1-1v-4a1 1 0 0 1 1-1h2.33Z"" /> </svg>";
        public const string History = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor"" > <path fill-rule=""evenodd"" d=""M2.954 7.807A1 1 0 0 0 3.968 9c.064.002.13-.003.196-.014l3-.5a1 1 0 0 0-.328-1.972l-.778.13a8 8 0 1 1-2.009 6.247 1 1 0 0 0-1.988.219C2.614 18.11 6.852 22 12 22c5.523 0 10-4.477 10-10S17.523 2 12 2a9.975 9.975 0 0 0-7.434 3.312l-.08-.476a1 1 0 0 0-1.972.328l.44 2.643ZM12 7a1 1 0 0 1 1 1v3.586l2.207 2.207a1 1 0 0 1-1.414 1.414l-2.5-2.5A1 1 0 0 1 11 12V8a1 1 0 0 1 1-1Z"" clip-rule=""evenodd"" /> </svg>";
        public const string Document = @"<svg xmlns=""http://www.w3.org/2000/svg"" fill=""currentColor"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" > <g fill-rule=""evenodd"" clip-rule=""evenodd""> <path d=""M8 10a1 1 0 0 1 1-1h6a1 1 0 0 1 0 2H9a1 1 0 0 1-1-1Zm0 4a1 1 0 0 1 1-1h4a1 1 0 1 1 0 2H9a1 1 0 0 1-1-1Z"" /> <path d=""M14.724 4.055c-.203-.049-.43-.055-1.212-.055H9.3c-.857 0-1.439 0-1.889.038-.438.035-.663.1-.819.18a2 2 0 0 0-.874.874c-.08.156-.145.38-.18.82C5.5 6.361 5.5 6.942 5.5 7.8v8.4c0 .857 0 1.439.038 1.889.035.438.1.663.18.819a2 2 0 0 0 .874.874c.156.08.38.145.819.18C7.861 20 8.443 20 9.3 20h5.4c.857 0 1.439 0 1.889-.038.438-.035.663-.1.819-.18a2 2 0 0 0 .874-.874c.08-.156.145-.38.18-.819.037-.45.038-1.032.038-1.889V8.988c0-.781-.006-1.009-.055-1.212-.05-.204-.13-.4-.24-.578-.109-.179-.265-.344-.818-.897l-1.188-1.188c-.553-.552-.718-.709-.897-.818a2.002 2.002 0 0 0-.578-.24ZM13.614 2c.635 0 1.114 0 1.577.11a4 4 0 0 1 1.156.48c.406.248.745.588 1.194 1.037l.072.072 1.188 1.188.072.072c.45.449.789.788 1.038 1.194a4 4 0 0 1 .479 1.156c.11.463.11.942.11 1.577v7.355c0 .805 0 1.47-.044 2.01-.046.563-.145 1.08-.392 1.565a4 4 0 0 1-1.748 1.748c-.485.247-1.002.346-1.564.392-.541.044-1.206.044-2.01.044H9.258c-.805 0-1.47 0-2.01-.044-.563-.046-1.08-.145-1.565-.392a4 4 0 0 1-1.748-1.748c-.247-.485-.346-1.002-.392-1.564-.044-.541-.044-1.206-.044-2.01V7.758c0-.805 0-1.47.044-2.01.046-.563.145-1.08.392-1.565a4 4 0 0 1 1.748-1.748c.485-.247 1.002-.346 1.564-.392C7.79 2 8.454 2 9.258 2h4.356Z"" /> </g> </svg>";
        public const string CheckCircle = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor"" > <path d=""M12 4C7.58172 4 4 7.58172 4 12C4 16.4183 7.58172 20 12 20C16.4183 20 20 16.4183 20 12C20 7.58172 16.4183 4 12 4ZM2 12C2 6.47715 6.47715 2 12 2C17.5228 2 22 6.47715 22 12C22 17.5228 17.5228 22 12 22C6.47715 22 2 17.5228 2 12ZM16.0755 7.93219C16.5272 8.25003 16.6356 8.87383 16.3178 9.32549L11.5678 16.0755C11.3931 16.3237 11.1152 16.4792 10.8123 16.4981C10.5093 16.517 10.2142 16.3973 10.0101 16.1727L7.51006 13.4227C7.13855 13.014 7.16867 12.3816 7.57733 12.0101C7.98598 11.6386 8.61843 11.6687 8.98994 12.0773L10.6504 13.9039L14.6822 8.17451C15 7.72284 15.6238 7.61436 16.0755 7.93219Z"" fill=""currentColor"" /> </svg>";
        public const string Lock = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor"" > <path fill-rule=""evenodd"" d=""M12 4a4 4 0 0 0-4 4h8a4 4 0 0 0-4-4Zm-6 6a1 1 0 0 0-1 1v8a1 1 0 0 0 1 1h12a1 1 0 0 0 1-1v-8a1 1 0 0 0-1-1H6Zm0-2a6 6 0 1 1 12 0 3 3 0 0 1 3 3v8a3 3 0 0 1-3 3H6a3 3 0 0 1-3-3v-8a3 3 0 0 1 3-3Zm4 6a2 2 0 1 1 3 1.732V17a1 1 0 1 1-2 0v-1.268A2 2 0 0 1 10 14Z"" clip-rule=""evenodd"" /> </svg>";
        public const string Clock = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor"" > <path d=""M12 4C7.58172 4 4 7.58172 4 12C4 16.4183 7.58172 20 12 20C16.4183 20 20 16.4183 20 12C20 7.58172 16.4183 4 12 4ZM2 12C2 6.47715 6.47715 2 12 2C17.5228 2 22 6.47715 22 12C22 17.5228 17.5228 22 12 22C6.47715 22 2 17.5228 2 12ZM12 6C12.5523 6 13 6.44772 13 7V12C13 12.2652 12.8946 12.5196 12.7071 12.7071L10.2071 15.2071C9.81658 15.5976 9.18342 15.5976 8.79289 15.2071C8.40237 14.8166 8.40237 14.1834 8.79289 13.7929L11 11.5858V7C11 6.44772 11.4477 6 12 6Z"" fill=""currentColor"" /> </svg>";
    }
    // ---------------------------------------------------------------------------
    // Self-drawn UI toolkit: shared tokens, SVG rasterization and native helpers.
    // Every independent window and control below paints itself; only the native
    // text input caret is kept for IME / selection support.
    // ---------------------------------------------------------------------------
    private static class UiTheme
    {
        public static bool Light { get; private set; } = IsLightTheme();

        // Text is plain black (light) or plain white (dark).
        public static Color Text = Light ? Color.Black : Color.White;
        public static Color Muted = Text;
        public static Color Window = Light ? Color.White : Color.Black;
        public static Color Card = Color.Transparent;
        public static Color CardAlt = Color.Transparent;
        public static Color Header = Color.Transparent;
        public static Color HeaderText = Text;
        public static Color Input = Light ? Color.White : Color.Black;
        public static Color InputControl = Light ? Color.FromArgb(248, 249, 251) : Color.FromArgb(40, 43, 49);
        public static Color InputReadOnly = Light ? Color.FromArgb(238, 240, 244) : Color.FromArgb(34, 37, 42);
        public static Color Border = Light ? Color.FromArgb(60, 0, 0, 0) : Color.FromArgb(60, 255, 255, 255);
        public static Color BorderStrong = Light ? Color.FromArgb(95, 0, 0, 0) : Color.FromArgb(95, 255, 255, 255);
        public static Color Accent = Text;
        public static Color AccentSoft = Light ? Color.FromArgb(26, 0, 0, 0) : Color.FromArgb(26, 255, 255, 255);
        public static Color Hover = Light ? Color.FromArgb(16, 0, 0, 0) : Color.FromArgb(16, 255, 255, 255);
        public static Color Pressed = Light ? Color.FromArgb(30, 0, 0, 0) : Color.FromArgb(30, 255, 255, 255);
        // Caption hover uses the same wash Windows 11 paints on the minimize and
        // maximize boxes; the close box keeps its own red in the window code.
        public static Color CaptionHover = Light ? Color.FromArgb(18, 0, 0, 0) : Color.FromArgb(22, 255, 255, 255);
        public static Color Danger = Text;
        public static Color DangerSoft = Hover;
        public static Color Success = Text;
        public static Color InverseText = Light ? Color.White : Color.Black;
        // All controls use the black DWM color key.
        public static Color ControlBack = Color.Black;

        // Single source of truth for every acrylic surface (settings window,
        // tray menu, popup menus). Alpha is the one color-concentration knob;
        // blur radius comes from the one ACCENT_ENABLE_BLURBEHIND call in
        // UiNative.ApplyBlur, so it is identical everywhere.
        // Light mode gets a very slight white wash; dark mode keeps only the
        // raw DWM blur. Both use this one value across window and all menus.
        public static int AcrylicAlpha => Light ? 50 : 0;
        public static Color AcrylicSurface = MakeAcrylicSurface();
        public static Color[] ChartColors = BuildChartColors();

        private static Color MakeAcrylicSurface() => Light
            ? Color.FromArgb(AcrylicAlpha, 230, 230, 232)
            : Color.FromArgb(0, 0, 0, 0);

        public static event EventHandler? ThemeChanged;

        private static Color[] BuildChartColors() => Light
            ? [Color.FromArgb(91, 122, 153), Color.FromArgb(114, 144, 172), Color.FromArgb(137, 165, 189), Color.FromArgb(160, 185, 204), Color.FromArgb(183, 203, 217)]
            : [Color.FromArgb(143, 174, 203), Color.FromArgb(124, 155, 185), Color.FromArgb(105, 136, 166), Color.FromArgb(86, 117, 147), Color.FromArgb(67, 98, 128)];

        /// <summary>Re-reads the Windows app theme and updates every token.</summary>
        public static void Refresh()
        {
            Light = IsLightTheme();
            Text = Light ? Color.Black : Color.White;
            Muted = Text;
            Window = Light ? Color.White : Color.Black;
            Card = Color.Transparent;
            CardAlt = Color.Transparent;
            Header = Color.Transparent;
            HeaderText = Text;
            Input = Light ? Color.White : Color.Black;
            InputControl = Light ? Color.FromArgb(248, 249, 251) : Color.FromArgb(40, 43, 49);
            InputReadOnly = Light ? Color.FromArgb(238, 240, 244) : Color.FromArgb(34, 37, 42);
            Border = Light ? Color.FromArgb(60, 0, 0, 0) : Color.FromArgb(60, 255, 255, 255);
            BorderStrong = Light ? Color.FromArgb(95, 0, 0, 0) : Color.FromArgb(95, 255, 255, 255);
            Accent = Text;
            AccentSoft = Light ? Color.FromArgb(26, 0, 0, 0) : Color.FromArgb(26, 255, 255, 255);
            Hover = Light ? Color.FromArgb(16, 0, 0, 0) : Color.FromArgb(16, 255, 255, 255);
            Pressed = Light ? Color.FromArgb(30, 0, 0, 0) : Color.FromArgb(30, 255, 255, 255);
            CaptionHover = Light ? Color.FromArgb(18, 0, 0, 0) : Color.FromArgb(22, 255, 255, 255);
            Danger = Text;
            DangerSoft = Hover;
            Success = Text;
            InverseText = Light ? Color.White : Color.Black;
            ControlBack = Color.Black;
            AcrylicSurface = MakeAcrylicSurface();
            ChartColors = BuildChartColors();
            ThemeChanged?.Invoke(null, EventArgs.Empty);
        }

        public const int RadiusCard = 14;
        public const int RadiusControl = 9;
        public const int RadiusSmall = 6;

        // REAL-DPI FIX. A point font is rasterized by GDI+ using the HDC's
        // LOGPIXELSX (Graphics.DpiX). On a PerMonitorV2 process Windows does not
        // update that GDI metric when the display scale changes: after a live
        // 100<->125 switch Graphics.DpiX still reports the process-start DPI
        // (verified on a real machine: GetDpiForWindow=120 but Graphics.DpiX=96).
        // So a static point font never changes size until the whole app restarts.
        // Every font here is therefore a GraphicsUnit.Pixel font built at the
        // window's real DPI and cached per DPI. Design sizes stay in points at
        // 96 DPI; pixel size = points * dpi / 72.
        private static int _fontDpi = 96;
        private static readonly Dictionary<(string Name, float Points, FontStyle Style, int Dpi), Font> FontCache = new();

        /// <summary>
        /// Real DPI used for text rasterization. Set from each window's
        /// GetDpiForWindow on load and on WM_DPICHANGED. Never derived from
        /// Graphics.DpiX, which is frozen at process start on this OS.
        /// </summary>
        public static int FontDpi
        {
            get => _fontDpi;
            set
            {
                if (value <= 0 || value == _fontDpi) return;
                _fontDpi = value;
            }
        }

        private static Font CachedFont(string name, float points, FontStyle style) =>
            CachedFont(name, points, style, _fontDpi);

        private static Font CachedFont(string name, float points, FontStyle style, int dpi)
        {
            var key = (name, points, style, dpi);
            if (FontCache.TryGetValue(key, out var cached))
                return cached;
            var font = new Font(name, points * dpi / 72f, style, GraphicsUnit.Pixel);
            FontCache[key] = font;
            return font;
        }

        public static Font Font => CachedFont("Segoe UI", 9f, FontStyle.Regular);
        public static Font FontMedium => CachedFont("Segoe UI", 9f, FontStyle.Bold);
        public static Font FontTitle => CachedFont("Segoe UI", 12f, FontStyle.Bold);
        public static Font FontCaption => CachedFont("Segoe UI", 8.5f, FontStyle.Regular);
        public static Font FontIcon => CachedFont("Segoe UI", 14f, FontStyle.Regular);
        public static Font CaptionFont => CachedFont("Segoe UI", 9f, FontStyle.Regular);

        public const TextFormatFlags TextFlags =
            TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;

        // DPI handling: the key carries the *device-pixel* size, which callers
        // derive from S(g, design) / Scale(design, control). A scale switch
        // therefore produces a different key and a freshly rasterized bitmap;
        // no cache entry from the old DPI is ever reused.
        private static readonly Dictionary<(string Svg, int Size, int Color), Bitmap> IconCache = new();

        public static Bitmap Icon(string svg, Color color, int size = 16)
        {
            var key = (svg, size, color.ToArgb());
            if (IconCache.TryGetValue(key, out var cached))
                return cached;
            var hex = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
            var bitmap = SvgDocument.FromSvg<SvgDocument>(svg.Replace("currentColor", hex, StringComparison.Ordinal))
                .Draw(size, size);
            IconCache[key] = bitmap;
            return bitmap;
        }

        /// <summary>
        /// Converts one 96-DPI design pixel to device pixels for the surface
        /// being painted. Every hand-written metric in the control painters goes
        /// through this, so a control whose bounds WinForms already scaled keeps
        /// its internal rhythm at 125%, 150% or 225% alike.
        /// </summary>
        public static int S(Graphics g, int design) =>
            Math.Max(1, (int)Math.Round(design * UiTheme.FontDpi / 96.0));

        public static void DrawIcon(Graphics g, string svg, Color color, Rectangle bounds, int size = 16)
        {
            // SVG icons are cached per pixel size, so the request is scaled to the
            // device the control is painted on; otherwise they stay 96-DPI sized
            // inside rectangles that grew.
            var scaledSize = S(g, size);
            var icon = Icon(svg, color, scaledSize);
            g.DrawImage(icon, bounds.Left + (bounds.Width - icon.Width) / 2,
                bounds.Top + (bounds.Height - icon.Height) / 2, icon.Width, icon.Height);
        }

        /// <summary>
        /// GDI+ text with explicit anti-aliased hinting. ClearType (the default
        /// for TextRenderer) has no opaque background on an acrylic window and
        /// renders pale, fringed glyphs; this stays crisp and readable.
        /// </summary>
        private static StringFormat BuildFormat(TextFormatFlags flags)
        {
            var format = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = flags.HasFlag(TextFormatFlags.HorizontalCenter) ? StringAlignment.Center
                    : flags.HasFlag(TextFormatFlags.Right) ? StringAlignment.Far
                    : StringAlignment.Near,
                LineAlignment = flags.HasFlag(TextFormatFlags.VerticalCenter) ? StringAlignment.Center
                    : StringAlignment.Near,
                Trimming = flags.HasFlag(TextFormatFlags.EndEllipsis)
                    ? StringTrimming.EllipsisCharacter
                    : flags.HasFlag(TextFormatFlags.WordBreak) ? StringTrimming.Word : StringTrimming.None
            };
            if (!flags.HasFlag(TextFormatFlags.WordBreak))
                format.FormatFlags |= StringFormatFlags.NoWrap;
            return format;
        }

        /// <summary>
        /// Measures with the same GDI+ engine, font and StringFormat that
        /// DrawText uses. TextRenderer (ClearType) reported a different height,
        /// which could cut the last line of a long message.
        /// </summary>
        public static Size MeasureText(Graphics g, string text, Font font, int width, TextFormatFlags flags)
        {
            if (string.IsNullOrEmpty(text))
                return Size.Empty;
            using var format = BuildFormat(flags);
            var size = g.MeasureString(text, font, new SizeF(Math.Max(1, width), 100000f), format);
            return new Size((int)Math.Ceiling(size.Width), (int)Math.Ceiling(size.Height));
        }

        public static void DrawText(Graphics g, string text, Font font, Rectangle bounds, Color color, TextFormatFlags flags)
        {
            if (string.IsNullOrEmpty(text)) return;
            using var format = BuildFormat(flags);
            var originalHint = g.TextRenderingHint;
            // Smooth, grid-fitted edges. The background behind each control is
            // opaque in dark mode, so anti-aliasing no longer leaves a light box.
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using var brush = new SolidBrush(color);
            g.DrawString(text, font, brush, bounds, format);
            g.TextRenderingHint = originalHint;
        }

        public static int Scale(int value, Control control)
        {
            // Same rule as AcrylicSettingsForm.S: the HWND's DPI is the one GDI+
            // paints with. DeviceDpi can be stale during a live switch.
            var windowDpi = control.IsHandleCreated ? UiNative.WindowDpi(control.Handle) : 0;
            var dpi = windowDpi > 0 ? windowDpi : Math.Max(96, control.DeviceDpi);
            return Math.Max(1, (int)Math.Round(value * dpi / 96f));
        }
    }

    /// <summary>Live DWM backdrop shared by the window and every menu.</summary>
    private static class UiNative
    {
        private const int AccentEnableBlurBehind = 3;
        private const int AccentEnableAcrylicBlurBehind = 4;
        private const int WcaAccentPolicy = 19;
        private const int DwmwaWindowCornerPreference = 33;
        private const int DwmwcpRound = 2;
        private const int DwmwaBorderColor = 34;
        private const int DwmwaColorNone = unchecked((int)0xFFFFFFFE);

        // SM_CXSIZEFRAME / SM_CYSIZEFRAME / SM_CXPADDEDBORDER are the exact
        // metrics Windows uses for a sizable window's grabbable border. Reading
        // them (instead of a hard-coded 3/6/8 px) keeps the grip identical to
        // the native frame on every Windows/DPI combination.
        private const int SmCxSizeFrame = 32;
        private const int SmCySizeFrame = 33;
        private const int SmCxPaddedBorder = 92;

        [StructLayout(LayoutKind.Sequential)]
        private struct AccentPolicy
        {
            public int AccentState;
            public int AccentFlags;
            public int GradientColor;
            public int AnimationId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowCompositionAttributeData
        {
            public int Attribute;
            public nint Data;
            public int SizeOfData;
        }

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowCompositionAttribute(nint hwnd, ref WindowCompositionAttributeData data);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);

        [DllImport("user32.dll", EntryPoint = "GetSystemMetricsForDpi")]
        private static extern int GetSystemMetricsForDpi(int index, uint dpi);

        [DllImport("user32.dll")]
        private static extern nint CreateRoundRectRgn(int x1, int y1, int x2, int y2, int w, int h);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int SetWindowRgn(nint hwnd, nint hrgn, [MarshalAs(UnmanagedType.Bool)] bool redraw);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ReleaseCapture();

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        public static extern nint SendMessage(nint hWnd, uint msg, nint wParam, nint lParam);

        public static bool ApplyBlur(nint hwnd)
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134))
                return false;
            try
            {
                // One uniform DWM backdrop for the window and both menus.
                var tint = UiTheme.AcrylicSurface;
                var gradient = (tint.A << 24) | (tint.B << 16) | (tint.G << 8) | tint.R;
                var policy = UiTheme.AcrylicAlpha > 0
                    ? new AccentPolicy
                    {
                        AccentState = AccentEnableAcrylicBlurBehind,
                        AccentFlags = 2,
                        GradientColor = gradient
                    }
                    : new AccentPolicy { AccentState = AccentEnableBlurBehind };
                var size = Marshal.SizeOf<AccentPolicy>();
                var memory = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(policy, memory, false);
                    var data = new WindowCompositionAttributeData
                    {
                        Attribute = WcaAccentPolicy,
                        Data = memory,
                        SizeOfData = size
                    };
                    return SetWindowCompositionAttribute(hwnd, ref data);
                }
                finally { Marshal.FreeHGlobal(memory); }
            }
            catch { return false; }
        }

        private static int SystemMetric(int index, int dpi)
        {
            // GetSystemMetrics reports the system-DPI value under PerMonitorV2;
            // GetSystemMetricsForDpi resolves the same metric at the window's
            // own DPI. Without this, a 125% window on a 100% system (or vice
            // versa) gets a grip that is too small or too large. The app targets
            // Windows 10 19041, so GetSystemMetricsForDpi is always present; the
            // fallback only guards an unexpected down-level host.
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134))
                return GetSystemMetricsForDpi(index, (uint)Math.Max(96, dpi));
            return GetSystemMetrics(index);
        }

        [DllImport("user32.dll")]
        private static extern int GetDpiForWindow(nint hwnd);

        public static int WindowDpi(nint hwnd) => hwnd == nint.Zero ? 0 : GetDpiForWindow(hwnd);

        [DllImport("user32.dll")]
        private static extern int GetDpiForSystem();

        public static int GetSystemDpi() => GetDpiForSystem();

        /// <summary>Width of the left/right resize grip, in device pixels.</summary>
        public static int ResizeGripWidth(int dpi) => Math.Max(2,
            SystemMetric(SmCxSizeFrame, dpi) + SystemMetric(SmCxPaddedBorder, dpi));

        /// <summary>Height of the top/bottom resize grip, in device pixels.</summary>
        public static int ResizeGripHeight(int dpi) => Math.Max(2,
            SystemMetric(SmCySizeFrame, dpi) + SystemMetric(SmCxPaddedBorder, dpi));

        public static void PrepareWindow(Form form, int radius)
        {
            form.HandleCreated += (_, _) =>
            {
                UpdateRegion(form, radius);
                int corner = DwmwcpRound;
                int noBorder = DwmwaColorNone;
                _ = DwmSetWindowAttribute(form.Handle, DwmwaWindowCornerPreference, ref corner, sizeof(int));
                _ = DwmSetWindowAttribute(form.Handle, DwmwaBorderColor, ref noBorder, sizeof(int));
            };
            form.Shown += (_, _) => ApplyBlur(form.Handle);
            form.Resize += (_, _) =>
            {
                if (form.IsHandleCreated)
                    UpdateRegion(form, radius);
            };
        }

        private static void UpdateRegion(Form form, int radius)
        {
            try
            {
                // ClientSize is already in physical pixels under PerMonitorV2;
                // only the corner radius needs DPI adjustment.
                var scale = Math.Max(1f, form.DeviceDpi / 96f);
                var w = Math.Max(1, form.ClientSize.Width);
                var h = Math.Max(1, form.ClientSize.Height);
                var r = Math.Max(2, (int)Math.Round(radius * scale));
                var region = CreateRoundRectRgn(0, 0, w + 1, h + 1, r, r);
                _ = SetWindowRgn(form.Handle, region, true);
            }
            catch { }
        }

        /// <summary>
        /// Caption-window setup. Deliberately no SetWindowRgn here: a window
        /// region disables every DWM transition, so the corners come from the
        /// native Windows 11 rounding instead, and the blur stays untouched.
        /// </summary>
        public static void PrepareCaptionWindow(Form form)
        {
            form.HandleCreated += (_, _) =>
            {
                int corner = DwmwcpRound;
                int noBorder = DwmwaColorNone;
                _ = DwmSetWindowAttribute(form.Handle, DwmwaWindowCornerPreference, ref corner, sizeof(int));
                _ = DwmSetWindowAttribute(form.Handle, DwmwaBorderColor, ref noBorder, sizeof(int));
            };
            form.Shown += (_, _) => ApplyBlur(form.Handle);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MinMaxInfo
        {
            public NativePoint Reserved;
            public NativePoint MaxSize;
            public NativePoint MaxPosition;
            public NativePoint MinTrackSize;
            public NativePoint MaxTrackSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorInfo
        {
            public int Size;
            public NativeRect Monitor;
            public NativeRect Work;
            public int Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TrackMouseEventData
        {
            public int Size;
            public int Flags;
            public nint HwndTrack;
            public int HoverTime;
        }

        [DllImport("user32.dll")]
        private static extern nint MonitorFromWindow(nint hwnd, int flags);

        [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TrackMouseEvent(ref TrackMouseEventData data);

        /// <summary>Screen rect of the monitor work area for the given window.</summary>
        public static bool TryGetWorkArea(nint hwnd, out Rectangle work)
        {
            work = Rectangle.Empty;
            try
            {
                var monitor = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
                if (monitor == nint.Zero)
                    return false;
                var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                if (!GetMonitorInfo(monitor, ref info))
                    return false;
                work = Rectangle.FromLTRB(info.Work.Left, info.Work.Top, info.Work.Right, info.Work.Bottom);
                return true;
            }
            catch { return false; }
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DrawIconEx(nint hdc, int x, int y, nint icon, int width, int height,
            uint step, nint flickerFreeBrush, uint flags);

        private const uint DiNormal = 0x0003;

        /// <summary>
        /// Draws an icon the way Windows does: DrawIconEx picks the best frame out
        /// of the .ico for the requested size, so it stays sharp at any DPI.
        /// Icon.ToBitmap() + DrawImage would scale whatever bitmap happens to be
        /// first in the file.
        /// </summary>
        public static void DrawIcon(Graphics graphics, Icon icon, Rectangle bounds)
        {
            var hdc = graphics.GetHdc();
            try
            {
                _ = DrawIconEx(hdc, bounds.Left, bounds.Top, icon.Handle,
                    bounds.Width, bounds.Height, 0, nint.Zero, DiNormal);
            }
            finally { graphics.ReleaseHdc(hdc); }
        }

        /// <summary>Asks Windows for WM_NCMOUSELEAVE so the caption hover clears.</summary>
        public static bool TrackMouseLeave(nint hwnd)
        {
            try
            {
                var data = new TrackMouseEventData
                {
                    Size = Marshal.SizeOf<TrackMouseEventData>(),
                    Flags = 0x00000002 | 0x00000010, // TME_LEAVE | TME_NONCLIENT
                    HwndTrack = hwnd
                };
                return TrackMouseEvent(ref data);
            }
            catch { return false; }
        }

        public static void BeginDrag(Control control)
        {
            if (control.Parent is not Form)
                return;
            ReleaseCapture();
            const uint wmNcButtonDown = 0x00A1;
            const int htCaption = 2;
            _ = SendMessage(control.Parent.Handle, wmNcButtonDown, (nint)htCaption, nint.Zero);
        }
    }

    private sealed class UiPanel : Panel
    {
        public bool Card { get; set; }
        public bool Strong { get; set; }
        public int Radius { get; set; } = UiTheme.RadiusCard;

        public UiPanel()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = UiTheme.ControlBack;
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
        }
    }

    private sealed class UiLabel : Control
    {
        private bool _muted;
        private bool _bold;

        public UiLabel(string text = "", bool muted = false, bool bold = false)
        {
            Text = text;
            _muted = muted;
            _bold = bold;
            SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor | ControlStyles.AllPaintingInWmPaint, true);
            BackColor = UiTheme.ControlBack;
            AutoSize = true;
        }

        public bool Muted
        {
            get => _muted;
            set { _muted = value; Invalidate(); }
        }

        public bool Bold
        {
            get => _bold;
            set { _bold = value; Invalidate(); }
        }

        private Font EffectiveFont => _bold ? UiTheme.FontMedium : UiTheme.Font;

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.Clear(Color.Transparent);
            if (string.IsNullOrEmpty(Text))
                return;
            UiTheme.DrawText(e.Graphics, Text, EffectiveFont, ClientRectangle,
                _muted ? UiTheme.Muted : UiTheme.Text,
                UiTheme.TextFlags | TextFormatFlags.WordBreak | TextFormatFlags.Left);
        }

        public override Size GetPreferredSize(Size proposedSize)
        {
            if (string.IsNullOrEmpty(Text))
                return new Size(0, 0);
            var width = proposedSize.Width > 0 ? proposedSize.Width : 100000;
            using var g = CreateGraphics();
            var size = UiTheme.MeasureText(g, Text, EffectiveFont, width,
                UiTheme.TextFlags | TextFormatFlags.WordBreak | TextFormatFlags.Left);
            return new Size(Math.Min(size.Width, width), size.Height + 2);
        }
    }

    private sealed class UiButton : Control
    {
        private bool _hover;
        private bool _pressed;

        public string IconSvg { get; set; } = "";
        public bool Primary { get; set; }
        public bool Danger { get; set; }
        public bool Ghost { get; set; }
        public int IconSize { get; set; } = 15;
        public DialogResult DialogResult { get; set; }

        public void PerformClick() => OnClick(EventArgs.Empty);

        public UiButton(string text = "", string iconSvg = "")
        {
            Text = text;
            IconSvg = iconSvg;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = UiTheme.ControlBack;
            // Not AutoSize: WinForms would take the DPI-resolved preferred size
            // and then scale it again, which doubles the height at 225%. The size
            // below is expressed in 96-DPI design pixels, so the one Scale() pass
            // the window performs is the only conversion.
            AutoSize = false;
            Cursor = Cursors.Hand;
            Height = 34;
            ApplyDesignSize();
        }

        private void ApplyDesignSize()
        {
            using var g = CreateGraphics();
            var factor = Math.Max(1f, UiTheme.FontDpi / 96f);
            var textWidth = string.IsNullOrEmpty(Text)
                ? 0
                : (int)Math.Round(UiTheme.MeasureText(g, Text, UiTheme.FontMedium, 100000,
                    TextFormatFlags.NoPadding).Width / factor);
            var content = (string.IsNullOrEmpty(IconSvg) ? 0 : IconSize + 9) + textWidth;
            Width = Math.Max(64, content + 26);
            Height = 34;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; _pressed = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) _pressed = true;
            Invalidate();
            base.OnMouseDown(e);
        }
        protected override void OnMouseUp(MouseEventArgs e) { _pressed = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnClick(EventArgs e) { Invalidate(); base.OnClick(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            // Clear with the DWM color key so stale text from a previous paint
            // cannot show through the transparent acrylic surface.
            g.Clear(Color.Transparent);
            var color = Enabled ? UiTheme.Text : Color.FromArgb(110, UiTheme.Text);
            var iconSize = UiTheme.S(g, IconSize);
            var gap = UiTheme.S(g, 9);
            var padding = UiTheme.S(g, 13);
            var contentWidth = GetContentWidth(g, iconSize, gap);
            var x = (ClientSize.Width - contentWidth) / 2;
            if (!string.IsNullOrEmpty(IconSvg))
            {
                UiTheme.DrawIcon(g, IconSvg, color,
                    new Rectangle(x, 0, iconSize, ClientSize.Height), IconSize);
                x += iconSize + gap;
            }
            var textRect = new Rectangle(x, 0, Math.Max(1, ClientSize.Width - x - padding), ClientSize.Height);
            if (!string.IsNullOrEmpty(Text))
            {
                UiTheme.DrawText(g, Text, UiTheme.FontMedium, textRect, color, UiTheme.TextFlags);
                if (Enabled && (_hover || _pressed))
                {
                    using var underline = new Pen(color, Math.Max(1f, UiTheme.FontDpi / 96f));
                    var baseline = ClientSize.Height - UiTheme.S(g, 4);
                    g.DrawLine(underline, textRect.Left, baseline, textRect.Right - UiTheme.S(g, 4), baseline);
                }
            }
        }

        private int GetContentWidth(Graphics g, int iconSize, int gap)
        {
            var width = 0;
            if (!string.IsNullOrEmpty(IconSvg)) width += iconSize + gap;
            if (!string.IsNullOrEmpty(Text))
                width += UiTheme.MeasureText(g, Text, UiTheme.FontMedium, 100000, TextFormatFlags.NoPadding).Width;
            return width;
        }

        public override Size GetPreferredSize(Size proposedSize)
        {
            using var g = CreateGraphics();
            var width = GetContentWidth(g, UiTheme.S(g, IconSize), UiTheme.S(g, 9)) + UiTheme.S(g, 26);
            return new Size(Math.Max(UiTheme.S(g, 64), width), Math.Max(UiTheme.S(g, 30), Height));
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            if (IsHandleCreated) ApplyDesignSize();
        }
    }

    private sealed class UiCheckBox : Control
    {
        private bool _checked;

        public bool Checked
        {
            get => _checked;
            set
            {
                if (_checked == value) return;
                _checked = value;
                Invalidate();
                CheckedChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public event EventHandler? CheckedChanged;

        public UiCheckBox(string text = "", bool check = false)
        {
            Text = text;
            _checked = check;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = UiTheme.ControlBack;
            // Same reason as UiButton: an AutoSize control would be scaled twice.
            AutoSize = false;
            Cursor = Cursors.Hand;
            Height = 26;
            ApplyDesignSize();
        }

        private void ApplyDesignSize()
        {
            using var g = CreateGraphics();
            var factor = Math.Max(1f, UiTheme.FontDpi / 96f);
            var textWidth = string.IsNullOrEmpty(Text)
                ? 0
                : (int)Math.Round(UiTheme.MeasureText(g, Text, UiTheme.Font, 100000,
                    TextFormatFlags.NoPadding).Width / factor);
            Width = 18 + 9 + textWidth + 3;
            Height = 26;
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            if (IsHandleCreated) ApplyDesignSize();
        }

        protected override void OnClick(EventArgs e)
        {
            if (Enabled) Checked = !Checked;
            base.OnClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var boxSize = UiTheme.S(g, 18);
            var box = new Rectangle(0, (ClientSize.Height - boxSize) / 2, boxSize, boxSize);
            var textLeft = box.Right + UiTheme.S(g, 9);
            var color = Enabled ? UiTheme.Text : Color.FromArgb(110, UiTheme.Text);
            if (_checked)
            {
                using var fill = new SolidBrush(color);
                FillRoundedRectangle(g, fill, box, UiTheme.S(g, 5));
                var inner = UiTheme.S(g, 2);
                UiTheme.DrawIcon(g, UiIcons.Check, UiTheme.InverseText,
                    new Rectangle(box.X + inner, box.Y + inner, boxSize - inner * 2, boxSize - inner * 2), 15);
            }
            else
            {
                using var pen = new Pen(color, Math.Max(1f, UiTheme.FontDpi / 96f));
                DrawRoundedRectangle(g, pen, box, UiTheme.S(g, 5));
            }
            UiTheme.DrawText(g, Text, UiTheme.Font,
                new Rectangle(textLeft, 0, Math.Max(1, ClientSize.Width - textLeft), ClientSize.Height),
                color, UiTheme.TextFlags | TextFormatFlags.Left);
        }

        public override Size GetPreferredSize(Size proposedSize)
        {
            using var g = CreateGraphics();
            var textWidth = UiTheme.MeasureText(g, Text, UiTheme.Font, 100000, TextFormatFlags.NoPadding).Width;
            return new Size(textWidth + UiTheme.S(g, 18) + UiTheme.S(g, 9) + UiTheme.S(g, 3), UiTheme.S(g, 26));
        }
    }

    private class UiInput : Control
    {
        private string _text = "";
        private int _caret;
        private int _selectionAnchor;
        private bool _focused;
        private bool _dragging;

        public bool ReadOnly { get; set; }
        public char PasswordChar { get; set; }
        public string Placeholder { get; set; } = "";

        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string Text
        {
            get => _text;
            set
            {
                var next = value ?? string.Empty;
                if (_text == next) return;
                _text = next;
                _caret = Math.Min(_caret, _text.Length);
                _selectionAnchor = _caret;
                OnTextChanged(EventArgs.Empty);
                Invalidate();
            }
        }

        protected virtual int RightInset => 10;
        private int SelectionStart => Math.Min(_caret, _selectionAnchor);
        private int SelectionLength => Math.Abs(_caret - _selectionAnchor);

        public UiInput(string text = "")
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor |
                     ControlStyles.Selectable, true);
            BackColor = UiTheme.ControlBack;
            Height = 34;
            TabStop = true;
            Cursor = Cursors.IBeam;
            _text = text ?? "";
            _caret = _text.Length;
            _selectionAnchor = _caret;
        }

        protected virtual bool AcceptKey(char c) => true;

        public void FocusInput()
        {
            Focus();
            _focused = true;
            Invalidate();
        }

        public void SelectAll()
        {
            _selectionAnchor = 0;
            _caret = _text.Length;
            Invalidate();
        }

        public void SelectEnd()
        {
            _caret = _text.Length;
            _selectionAnchor = _caret;
            Invalidate();
        }

        private string DisplayText => PasswordChar == ' ' ? _text : new string(PasswordChar, _text.Length);

        private int Measure(Graphics g, string value) =>
            UiTheme.MeasureText(g, value, UiTheme.Font, 100000, TextFormatFlags.NoPadding).Width;

        private int CaretFromPoint(Point point)
        {
            using var g = CreateGraphics();
            var x = Math.Max(0, point.X - UiTheme.S(g, 11));
            var best = 0;
            var bestDelta = int.MaxValue;
            for (var i = 0; i <= _text.Length; i++)
            {
                var width = Measure(g, DisplayText[..i]);
                var delta = Math.Abs(width - x);
                if (delta < bestDelta) { bestDelta = delta; best = i; }
            }
            return best;
        }

        private void DeleteSelection()
        {
            if (SelectionLength == 0) return;
            _text = _text.Remove(SelectionStart, SelectionLength);
            _caret = SelectionStart;
            _selectionAnchor = _caret;
            OnTextChanged(EventArgs.Empty);
        }

        private void Insert(string value)
        {
            if (ReadOnly) return;
            var filtered = new string(value.Where(c => char.IsControl(c) || AcceptKey(c)).ToArray());
            if (filtered.Length == 0) return;
            DeleteSelection();
            _text = _text.Insert(_caret, filtered);
            _caret += filtered.Length;
            _selectionAnchor = _caret;
            OnTextChanged(EventArgs.Empty);
            Invalidate();
        }

        protected override bool IsInputKey(Keys keyData) => true;

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            var shift = e.Shift;
            if (e.Control && e.KeyCode == Keys.A) { SelectAll(); e.SuppressKeyPress = true; return; }
            if (e.Control && e.KeyCode == Keys.C) { CopySelection(); e.SuppressKeyPress = true; return; }
            if (e.Control && e.KeyCode == Keys.X) { CopySelection(); if (!ReadOnly) { DeleteSelection(); Invalidate(); } e.SuppressKeyPress = true; return; }
            if (e.Control && e.KeyCode == Keys.V) { try { Insert(Clipboard.GetText()); } catch { } e.SuppressKeyPress = true; return; }
            switch (e.KeyCode)
            {
                case Keys.Back:
                    if (!ReadOnly)
                    {
                        if (SelectionLength > 0) DeleteSelection();
                        else if (_caret > 0) { _text = _text.Remove(_caret - 1, 1); _caret--; _selectionAnchor = _caret; OnTextChanged(EventArgs.Empty); }
                        Invalidate();
                    }
                    e.SuppressKeyPress = true;
                    return;
                case Keys.Delete:
                    if (!ReadOnly)
                    {
                        if (SelectionLength > 0) DeleteSelection();
                        else if (_caret < _text.Length) { _text = _text.Remove(_caret, 1); OnTextChanged(EventArgs.Empty); }
                        Invalidate();
                    }
                    e.SuppressKeyPress = true;
                    return;
                case Keys.Left:
                    _caret = Math.Max(0, _caret - 1);
                    if (!shift) _selectionAnchor = _caret;
                    Invalidate(); e.SuppressKeyPress = true; return;
                case Keys.Right:
                    _caret = Math.Min(_text.Length, _caret + 1);
                    if (!shift) _selectionAnchor = _caret;
                    Invalidate(); e.SuppressKeyPress = true; return;
                case Keys.Home:
                    _caret = 0; if (!shift) _selectionAnchor = _caret; Invalidate(); e.SuppressKeyPress = true; return;
                case Keys.End:
                    _caret = _text.Length; if (!shift) _selectionAnchor = _caret; Invalidate(); e.SuppressKeyPress = true; return;
                case Keys.Enter:
                    // Let the host handle Enter (grid commits / dialogs accept).
                    return;
            }
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            if (e.KeyChar == '\r' || e.KeyChar == '\n') return;
            if (char.IsControl(e.KeyChar))
            {
                if (e.KeyChar == '\b') return;
                e.Handled = true;
                return;
            }
            if (!AcceptKey(e.KeyChar)) { e.Handled = true; return; }
            Insert(e.KeyChar.ToString());
            e.Handled = true;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            FocusInput();
            _caret = CaretFromPoint(e.Location);
            _selectionAnchor = _caret;
            _dragging = true;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_dragging) return;
            _caret = CaretFromPoint(e.Location);
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            _dragging = false;
        }

        protected override void OnEnter(EventArgs e)
        {
            base.OnEnter(e);
            _focused = true;
            Invalidate();
        }

        protected override void OnLeave(EventArgs e)
        {
            base.OnLeave(e);
            _focused = false;
            Invalidate();
        }

        private void CopySelection()
        {
            if (SelectionLength == 0) return;
            try { Clipboard.SetText(_text.Substring(SelectionStart, SelectionLength)); } catch { }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.Clear(Color.Transparent);
            var inset = UiTheme.S(g, 11);
            var textRect = new Rectangle(inset, 0, Math.Max(1, ClientSize.Width - inset - UiTheme.S(g, RightInset)), ClientSize.Height);
            var display = DisplayText;
            if (string.IsNullOrEmpty(display) && !string.IsNullOrEmpty(Placeholder))
            {
                UiTheme.DrawText(g, Placeholder, UiTheme.Font, textRect,
                    Color.FromArgb(110, UiTheme.Text), UiTheme.TextFlags | TextFormatFlags.Left);
            }
            else
            {
                UiTheme.DrawText(g, display, UiTheme.Font, textRect,
                    ReadOnly ? Color.FromArgb(170, UiTheme.Text) : UiTheme.Text,
                    UiTheme.TextFlags | TextFormatFlags.Left);
            }
            if (!_focused) return;
            var caretIndex = Math.Clamp(_caret, 0, display.Length);
            var x = inset + Measure(g, display[..caretIndex]);
            var caretHeight = UiTheme.S(g, 16);
            var y = Math.Max(UiTheme.S(g, 7), (ClientSize.Height - caretHeight) / 2);
            using var caret = new Pen(UiTheme.Text, Math.Max(1f, UiTheme.FontDpi / 96f));
            g.DrawLine(caret, x, y, x, y + caretHeight);
        }
    }

    private sealed class UiNumberInput : UiInput
    {
        private const int StepperWidth = 30;
        private int _minimum = 1;
        private int _maximum = 65535;
        private bool _upHot;
        private bool _downHot;

        public int Minimum { get => _minimum; set { _minimum = value; Normalize(); } }
        public int Maximum { get => _maximum; set { _maximum = value; Normalize(); } }

        public int Value
        {
            get => int.TryParse(Text, out var value) ? Math.Clamp(value, _minimum, _maximum) : _minimum;
            set { Text = Math.Clamp(value, _minimum, _maximum).ToString(CultureInfo.InvariantCulture); }
        }

        protected override int RightInset => UiTheme.Scale(StepperWidth + 4, this);

        public UiNumberInput(int value = 1) : base(value.ToString(CultureInfo.InvariantCulture)) { }

        protected override bool AcceptKey(char c) => char.IsDigit(c);

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var up = UpBounds.Contains(e.Location);
            var down = DownBounds.Contains(e.Location);
            if (up != _upHot || down != _downHot)
            {
                _upHot = up;
                _downHot = down;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _upHot = _downHot = false;
            Invalidate();
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (UpBounds.Contains(e.Location)) Change(1);
            else if (DownBounds.Contains(e.Location)) Change(-1);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            DrawStepper(g, UpBounds, UiIcons.ChevronUp, _upHot);
            DrawStepper(g, DownBounds, UiIcons.ChevronDown, _downHot);
        }

        private Rectangle UpBounds
        {
            get
            {
                var width = UiTheme.Scale(StepperWidth - 2, this);
                var gap = UiTheme.Scale(2, this);
                var height = (ClientSize.Height - gap * 2) / 2;
                return new Rectangle(ClientSize.Width - width - gap, gap, width, height);
            }
        }

        private Rectangle DownBounds
        {
            get
            {
                var up = UpBounds;
                return new Rectangle(up.X, up.Bottom, up.Width, up.Height);
            }
        }

        private void DrawStepper(Graphics g, Rectangle bounds, string svg, bool hot)
        {
            UiTheme.DrawIcon(g, svg, hot ? UiTheme.Text : Color.FromArgb(150, UiTheme.Text), bounds, 11);
        }

        private void Change(int delta)
        {
            Value = Math.Clamp(Value + delta, _minimum, _maximum);
            FocusInput();
        }

        private void Normalize()
        {
            if (!string.IsNullOrWhiteSpace(Text))
                Value = Value;
        }
    }

    private sealed class UiListBox : Control
    {
        private readonly List<string> _items = new();
        private readonly HashSet<int> _selected = new();
        private int _hover = -1;
        private int _scroll;
        private const int RowHeight = 32;

        public IReadOnlyList<string> Items => _items;
        public IReadOnlyCollection<int> SelectedIndices => _selected;

        public UiListBox()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = UiTheme.ControlBack;
        }

        public void Add(string value) => _items.Add(value);
        public void RemoveSelected()
        {
            var remove = _selected.OrderByDescending(x => x).ToList();
            foreach (var index in remove)
                if (index >= 0 && index < _items.Count) _items.RemoveAt(index);
            _selected.Clear();
            _scroll = Math.Clamp(_scroll, 0, MaxScroll);
            Invalidate();
        }

        private int RowHeightPx => UiTheme.Scale(RowHeight, this);

        private int MaxScroll => Math.Max(0, _items.Count - Math.Max(1, (ClientSize.Height - UiTheme.Scale(6, this)) / RowHeightPx));

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            _scroll = Math.Clamp(_scroll - Math.Sign(e.Delta) * 3, 0, MaxScroll);
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var index = HitTest(e.Location);
            if (index != _hover) { _hover = index; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hover = -1;
            Invalidate();
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            var index = HitTest(e.Location);
            if (index < 0) return;
            if (ModifierKeys.HasFlag(Keys.Control))
            {
                if (!_selected.Add(index)) _selected.Remove(index);
            }
            else if (ModifierKeys.HasFlag(Keys.Shift) && _selected.Count > 0)
            {
                var start = _selected.Min();
                _selected.Clear();
                for (var i = Math.Min(start, index); i <= Math.Max(start, index); i++) _selected.Add(i);
            }
            else
            {
                _selected.Clear();
                _selected.Add(index);
            }
            Invalidate();
        }

        private int HitTest(Point point)
        {
            var index = (point.Y - UiTheme.Scale(3, this)) / RowHeightPx + _scroll;
            return index >= 0 && index < _items.Count ? index : -1;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            var rowHeight = RowHeightPx;
            if (_items.Count == 0)
            {
                UiTheme.DrawText(g, "暂无条目", UiTheme.Font, ClientRectangle, UiTheme.Text,
                    UiTheme.TextFlags | TextFormatFlags.HorizontalCenter);
                return;
            }

            var maxVisible = (ClientSize.Height - UiTheme.S(g, 6)) / rowHeight;
            for (var row = 0; row < maxVisible && _scroll + row < _items.Count; row++)
            {
                var index = _scroll + row;
                var rect = new Rectangle(UiTheme.S(g, 4), UiTheme.S(g, 3) + row * rowHeight,
                    ClientSize.Width - UiTheme.S(g, MaxScroll > 0 ? 22 : 9), rowHeight - UiTheme.S(g, 2));
                if (_selected.Contains(index))
                {
                    using var bar = new SolidBrush(UiTheme.Text);
                    g.FillRectangle(bar, rect.Left, rect.Top + UiTheme.S(g, 6),
                        Math.Max(1, UiTheme.S(g, 3)), rect.Height - UiTheme.S(g, 12));
                }
                UiTheme.DrawText(g, _items[index], UiTheme.Font,
                    new Rectangle(rect.Left + UiTheme.S(g, 12), rect.Top,
                        rect.Width - UiTheme.S(g, 18), rect.Height),
                    UiTheme.Text, UiTheme.TextFlags | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
            }

            if (MaxScroll <= 0) return;
            var padding = UiTheme.S(g, 12);
            var trackHeight = Math.Max(UiTheme.S(g, 30), (ClientSize.Height - padding) * maxVisible / _items.Count);
            var trackY = UiTheme.S(g, 6) + (long)(ClientSize.Height - padding - trackHeight) * _scroll / MaxScroll;
            using var thumb = new SolidBrush(UiTheme.Text);
            FillRoundedRectangle(g, thumb,
                new Rectangle(ClientSize.Width - UiTheme.S(g, 11), (int)trackY,
                    Math.Max(2, UiTheme.S(g, 4)), trackHeight), UiTheme.S(g, 2));
        }
    }

    private sealed class UiGridColumn
    {
        public string Title { get; set; } = "";
        public string Property { get; init; } = "";
        public float Weight { get; init; } = 1f;
        public Func<object, string>? Format { get; set; }
    }

    private sealed class UiGrid : Control
    {
        private System.Collections.IList? _source;
        private readonly HashSet<int> _selected = new();
        private int _hoverRow = -1;
        private int _scroll;
        private int _editRow = -1;
        private int _editColumn = -1;
        private UiInput? _editor;

        private const int HeaderHeight = 38;
        private const int RowHeight = 32;

        // Scaled once per use so the header, the rows and every hit test agree on
        // the same device-pixel rhythm at any monitor scale.
        private int HeaderPx => UiTheme.Scale(HeaderHeight, this);
        private int RowPx => UiTheme.Scale(RowHeight, this);

        public List<UiGridColumn> Columns { get; } = new();
        public bool AllowEdit { get; set; }
        public bool MultiSelect { get; set; }
        public int SortColumn { get; set; } = -1;
        public bool SortDescending { get; set; }
        public IReadOnlyCollection<int> SelectedRows => _selected;
        public event EventHandler<int>? HeaderClick;

        public UiGrid()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = UiTheme.ControlBack;
        }

        public void SetDataSource(System.Collections.IList source)
        {
            EndEdit();
            _source = source;
            _selected.Clear();
            _scroll = 0;
            Invalidate();
        }

        public int RowCount => _source?.Count ?? 0;

        public void AddRow(object row)
        {
            _source?.Add(row);
            _scroll = Math.Clamp(_scroll, 0, MaxScroll);
            Invalidate();
        }

        public void RemoveSelectedRows()
        {
            EndEdit();
            if (_source is null) return;
            foreach (var index in _selected.OrderByDescending(x => x).ToList())
                if (index >= 0 && index < _source.Count) _source.RemoveAt(index);
            _selected.Clear();
            _scroll = Math.Clamp(_scroll, 0, MaxScroll);
            Invalidate();
        }

        public void EndEdit()
        {
            if (_editor is null) return;
            var value = _editor.Text;
            var row = _editRow;
            var column = _editColumn;
            _editor = null;
            _editRow = _editColumn = -1;
            if (row >= 0 && column >= 0 && row < RowCount && column < Columns.Count)
                SetValue(row, column, value);
            Controls.Clear();
            Invalidate();
        }

        private void CancelEdit()
        {
            if (_editor is null) return;
            _editor = null;
            _editRow = _editColumn = -1;
            Controls.Clear();
            Invalidate();
        }

        private int[] GetColumnWidths()
        {
            var total = Columns.Sum(c => Math.Max(0.01f, c.Weight));
            var available = Math.Max(UiTheme.Scale(120, this), ClientSize.Width - UiTheme.Scale(30, this));
            var widths = new int[Columns.Count];
            var used = 0;
            for (var i = 0; i < Columns.Count; i++)
            {
                widths[i] = i == Columns.Count - 1
                    ? available - used
                    : Math.Max(UiTheme.Scale(40, this), (int)(available * Math.Max(0.01f, Columns[i].Weight) / total));
                used += widths[i];
            }
            return widths;
        }

        private Rectangle HeaderBounds(int column)
        {
            var widths = GetColumnWidths();
            var x = UiTheme.Scale(12, this);
            for (var i = 0; i < column; i++) x += widths[i];
            return new Rectangle(x, 0, widths[column], HeaderPx);
        }

        private Rectangle CellBounds(int row, int column)
        {
            var rect = HeaderBounds(column);
            rect.Y = HeaderPx + UiTheme.Scale(6, this) + (row - _scroll) * RowPx;
            rect.Height = RowPx - UiTheme.Scale(2, this);
            return rect;
        }

        private int MaxScroll => Math.Max(0, RowCount - Math.Max(1, (ClientSize.Height - HeaderPx - UiTheme.Scale(14, this)) / RowPx));

        private string GetText(int row, int column)
        {
            if (_source is null || row < 0 || row >= _source.Count || column < 0 || column >= Columns.Count)
                return "";
            var item = _source[row];
            if (item is null) return "";
            if (Columns[column].Format is Func<object, string> format)
                return format(item);
            var property = item.GetType().GetProperty(Columns[column].Property);
            return Convert.ToString(property?.GetValue(item), CultureInfo.CurrentCulture) ?? "";
        }

        private void SetValue(int row, int column, string value)
        {
            if (_source is null || row < 0 || row >= _source.Count || column < 0 || column >= Columns.Count)
                return;
            var item = _source[row];
            var property = item?.GetType().GetProperty(Columns[column].Property);
            if (property is null || !property.CanWrite || !property.PropertyType.IsAssignableFrom(typeof(string)))
                return;
            property.SetValue(item, value);
            Invalidate();
        }

        public void BeginEdit(int row, int column)
        {
            if (!AllowEdit || _source is null || propertyWritable(row, column) == false)
                return;
            EndEdit();
            var bounds = CellBounds(row, column);
            if (bounds.Bottom < HeaderPx || bounds.Top > ClientSize.Height)
                return;
            _editRow = row;
            _editColumn = column;
            _editor = new UiInput(GetText(row, column))
            {
                BackColor = Color.Transparent,
                Bounds = new Rectangle(bounds.X + UiTheme.Scale(2, this), bounds.Y + UiTheme.Scale(2, this),
                    Math.Max(UiTheme.Scale(40, this), bounds.Width - UiTheme.Scale(4, this)),
                    bounds.Height - UiTheme.Scale(4, this))
            };
            _editor.KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Enter) { EndEdit(); e.SuppressKeyPress = true; }
                else if (e.KeyCode == Keys.Escape) { CancelEdit(); e.SuppressKeyPress = true; }
            };
            Controls.Add(_editor);
            _editor.FocusInput();
            // Do not select the text: system selection highlighting makes the
            // inline value look washed out on the acrylic surface.
            _editor.SelectEnd();
            Invalidate();
        }

        private bool propertyWritable(int row, int column)
        {
            if (_source is null || row < 0 || row >= _source.Count || column < 0 || column >= Columns.Count)
                return false;
            return _source[row]?.GetType().GetProperty(Columns[column].Property)?.CanWrite == true;
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            _scroll = Math.Clamp(_scroll - Math.Sign(e.Delta) * 3, 0, MaxScroll);
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var row = e.Y >= HeaderPx + UiTheme.Scale(6, this)
                ? (e.Y - HeaderPx - UiTheme.Scale(6, this)) / RowPx + _scroll
                : -1;
            if (row != _hoverRow) { _hoverRow = row; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hoverRow = -1;
            Invalidate();
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (_editor is not null) EndEdit();
            var gutter = UiTheme.Scale(12, this);
            if (e.Y < HeaderPx && e.X >= gutter)
            {
                var widths = GetColumnWidths();
                var x = gutter;
                for (var i = 0; i < Columns.Count; i++)
                {
                    if (e.X < x + widths[i])
                    {
                        HeaderClick?.Invoke(this, i);
                        return;
                    }
                    x += widths[i];
                }
                return;
            }
            if (e.X > ClientSize.Width - UiTheme.Scale(14, this) && MaxScroll > 0)
            {
                var visible = Math.Max(1, (ClientSize.Height - HeaderPx - UiTheme.Scale(14, this)) / RowPx);
                if (e.Y < ClientSize.Height / 2) _scroll = Math.Max(0, _scroll - visible);
                else _scroll = Math.Min(MaxScroll, _scroll + visible);
                Invalidate();
                return;
            }
            if (e.Y < HeaderPx + UiTheme.Scale(6, this)) return;
            var row = (e.Y - HeaderPx - UiTheme.Scale(6, this)) / RowPx + _scroll;
            if (row < 0 || row >= RowCount)
            {
                _selected.Clear();
                Invalidate();
                return;
            }
            if (ModifierKeys.HasFlag(Keys.Control) && MultiSelect)
            {
                if (!_selected.Add(row)) _selected.Remove(row);
            }
            else if (ModifierKeys.HasFlag(Keys.Shift) && MultiSelect && _selected.Count > 0)
            {
                var start = _selected.Min();
                _selected.Clear();
                for (var i = Math.Min(start, row); i <= Math.Max(start, row); i++) _selected.Add(i);
            }
            else
            {
                _selected.Clear();
                _selected.Add(row);
            }
            Invalidate();
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (!AllowEdit || e.Y < HeaderPx + UiTheme.Scale(6, this)) return;
            var row = (e.Y - HeaderPx - UiTheme.Scale(6, this)) / RowPx + _scroll;
            if (row < 0 || row >= RowCount) return;
            var widths = GetColumnWidths();
            var x = UiTheme.Scale(12, this);
            for (var i = 0; i < Columns.Count; i++)
            {
                if (e.X < x + widths[i]) { BeginEdit(row, i); return; }
                x += widths[i];
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (AllowEdit && e.KeyCode == Keys.Delete && _selected.Count > 0)
            {
                RemoveSelectedRows();
                e.SuppressKeyPress = true;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            var header = HeaderPx;
            var rowPx = RowPx;
            var gutter = UiTheme.Scale(12, this);
            using var headerLine = new Pen(UiTheme.BorderStrong, Math.Max(1f, UiTheme.FontDpi / 96f));
            g.DrawLine(headerLine, gutter, header, ClientSize.Width - gutter, header);

            var widths = GetColumnWidths();
            var x = gutter;
            for (var i = 0; i < Columns.Count; i++)
            {
                var textRect = new Rectangle(x + UiTheme.Scale(12, this), 0,
                    Math.Max(1, widths[i] - UiTheme.Scale(24, this)), header);
                UiTheme.DrawText(g, Columns[i].Title, UiTheme.FontMedium, textRect,
                    i == SortColumn ? UiTheme.Accent : UiTheme.HeaderText,
                    UiTheme.TextFlags | TextFormatFlags.Left);
                if (i == SortColumn)
                {
                    var arrow = UiTheme.Scale(16, this);
                    UiTheme.DrawIcon(g, SortDescending ? UiIcons.ChevronDown : UiIcons.ChevronUp,
                        UiTheme.Accent, new Rectangle(textRect.Right - arrow, 0, arrow, header), 12);
                }
                x += widths[i];
            }

            var visible = Math.Max(1, (ClientSize.Height - header - UiTheme.Scale(14, this)) / rowPx);
            var clip = new Rectangle(UiTheme.Scale(2, this), header + 1,
                Math.Max(1, ClientSize.Width - UiTheme.Scale(4, this)),
                Math.Max(1, ClientSize.Height - header - UiTheme.Scale(3, this)));
            g.SetClip(clip);
            for (var row = _scroll; row < Math.Min(RowCount, _scroll + visible + 1); row++)
            {
                var y = header + UiTheme.Scale(6, this) + (row - _scroll) * rowPx;
                var rect = new Rectangle(UiTheme.Scale(4, this), y,
                    ClientSize.Width - UiTheme.Scale(MaxScroll > 0 ? 22 : 9, this),
                    rowPx - UiTheme.Scale(2, this));
                if (_selected.Contains(row))
                {
                    using var bar = new SolidBrush(UiTheme.Text);
                    g.FillRectangle(bar, rect.Left, rect.Top + UiTheme.Scale(6, this),
                        Math.Max(1, UiTheme.Scale(3, this)), rect.Height - UiTheme.Scale(12, this));
                }
                x = gutter;
                for (var column = 0; column < Columns.Count; column++)
                {
                    var cell = new Rectangle(x + UiTheme.Scale(10, this), rect.Y,
                        Math.Max(1, widths[column] - UiTheme.Scale(20, this)), rect.Height);
                    UiTheme.DrawText(g, GetText(row, column), UiTheme.Font, cell,
                        UiTheme.Text, UiTheme.TextFlags | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
                    x += widths[column];
                }
            }
            g.ResetClip();

            if (RowCount == 0)
            {
                UiTheme.DrawText(g, "暂无记录", UiTheme.Font, ClientRectangle, UiTheme.Muted,
                    UiTheme.TextFlags | TextFormatFlags.HorizontalCenter);
            }

            if (MaxScroll <= 0) return;
            var padding = UiTheme.Scale(12, this);
            var trackHeight = Math.Max(UiTheme.Scale(28, this),
                (ClientSize.Height - header - padding) * visible / RowCount);
            var trackY = header + UiTheme.Scale(6, this)
                + (long)(ClientSize.Height - header - padding - trackHeight) * _scroll / MaxScroll;
            using var thumb = new SolidBrush(UiTheme.Text);
            FillRoundedRectangle(g, thumb,
                new Rectangle(ClientSize.Width - UiTheme.Scale(12, this), (int)trackY,
                    Math.Max(2, UiTheme.Scale(4, this)), trackHeight), UiTheme.Scale(2, this));
        }
    }

    private sealed class UiTabs : Control
    {
        private int StripHeight => S(44);

        /// <summary>Scales a 96-DPI design value to the current monitor.</summary>
        private int S(int logical) => Math.Max(1, (int)Math.Round(logical * DeviceDpi / 96.0));
        private readonly List<(string Title, Control Content)> _pages = new();
        private int _selected;
        private int _hover = -1;

        public int SelectedIndex
        {
            get => _selected;
            set
            {
                var index = Math.Clamp(value, 0, Math.Max(0, _pages.Count - 1));
                if (_selected == index) return;
                _selected = index;
                UpdateVisibility();
                Invalidate();
                SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public event EventHandler? SelectedIndexChanged;

        public UiTabs()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = UiTheme.ControlBack;
        }

        public void AddPage(string title, Control content)
        {
            _pages.Add((title, content));
            Controls.Add(content);
            UpdateVisibility();
            PerformLayout();
            Invalidate();
        }

        public int AddPageReturningIndex(string title, Control content)
        {
            AddPage(title, content);
            return _pages.Count - 1;
        }

        public void RenamePage(int index, string title)
        {
            if (index < 0 || index >= _pages.Count) return;
            _pages[index] = (title, _pages[index].Content);
            Invalidate();
        }

        private void UpdateVisibility()
        {
            for (var i = 0; i < _pages.Count; i++)
                SetVisibleRecursive(_pages[i].Content, i == _selected);
        }

        private static void SetVisibleRecursive(Control control, bool visible)
        {
            control.Visible = visible;
            foreach (Control child in control.Controls)
                SetVisibleRecursive(child, visible);
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            // Assigning device-pixel bounds mid-scale would make Control.Scale
            // multiply them a second time. ApplyDpiScale's final ResumeLayout
            // and the form's LayoutReady pass both relayout afterwards.
            if (AcrylicSettingsForm.IsScaling)
                return;
            var top = StripHeight + S(8);
            var rect = new Rectangle(S(12), top, Math.Max(10, ClientSize.Width - S(24)), Math.Max(10, ClientSize.Height - top - S(12)));
            foreach (var page in _pages)
                page.Content.Bounds = rect;
        }

        private Rectangle TabBounds(int index)
        {
            var x = S(12);
            using var g = CreateGraphics();
            for (var i = 0; i < _pages.Count; i++)
            {
                var width = Math.Max(S(76), UiTheme.MeasureText(g, _pages[i].Title, UiTheme.FontMedium,
                    100000, TextFormatFlags.NoPadding).Width + S(32));
                var rect = new Rectangle(x, S(5), width, StripHeight - S(12));
                if (i == index) return rect;
                x += width + S(6);
            }
            return Rectangle.Empty;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var hover = -1;
            for (var i = 0; i < _pages.Count; i++)
                if (TabBounds(i).Contains(e.Location)) { hover = i; break; }
            if (hover != _hover) { _hover = hover; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hover = -1;
            Invalidate();
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            for (var i = 0; i < _pages.Count; i++)
                if (TabBounds(i).Contains(e.Location)) { SelectedIndex = i; return; }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            for (var i = 0; i < _pages.Count; i++)
            {
                var rect = TabBounds(i);
                var active = i == _selected;
                if (active)
                {
                    using var underline = new SolidBrush(UiTheme.Text);
                    g.FillRectangle(underline, rect.Left + S(10), rect.Bottom - S(2), rect.Width - S(20), Math.Max(1, S(2)));
                }
                UiTheme.DrawText(g, _pages[i].Title, active ? UiTheme.FontMedium : UiTheme.Font,
                    rect, UiTheme.Text, UiTheme.TextFlags | TextFormatFlags.HorizontalCenter);
            }
            using var line = new Pen(UiTheme.BorderStrong);
            g.DrawLine(line, S(12), StripHeight - 1, ClientSize.Width - S(12), StripHeight - 1);
        }
    }

    private sealed class UiMenuEntry
    {
        public string Text { get; init; } = "";
        public string IconSvg { get; init; } = "";
        public Action? Action { get; init; }
        public bool Checked { get; init; }
        public bool Separator { get; init; }
    }

    private sealed class UiMenuForm : Form
    {
        private const int ItemHeight = 34;
        private const int PaddingY = 6;
        private const int MenuWidth = 224;
        private readonly List<UiMenuEntry> _entries;
        private int _hover = -1;
        private bool _opening = true;

        // A borderless popup has no WinForms auto-scaling, so every metric is
        // converted here instead. UiTheme.Scale reads the window's real DPI,
        // which stays in step with GDI+ text even during a live switch.
        private int Px(int design) => UiTheme.Scale(design, this);
        private int ItemPx => Px(ItemHeight);
        private int PaddingPx => Px(PaddingY);
        private Size DesiredClientSize => new(Px(MenuWidth), PaddingPx * 2 + _entries.Count * ItemPx);

        public UiMenuForm(IEnumerable<UiMenuEntry> entries)
        {
            _entries = entries.ToList();
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual; // ShowAtCursor / ShowUnder set Location
            BackColor = UiTheme.ControlBack;
            DoubleBuffered = true;
            ResizeRedraw = true;
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = DesiredClientSize;
            UiNative.PrepareWindow(this, UiTheme.RadiusControl);
            Shown += (_, _) =>
            {
                UiNative.ApplyBlur(Handle);
                BeginInvoke(new Action(() => _opening = false));
            };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            // The handle is created after ShowAtCursor has placed the menu on the
            // cursor's monitor, so the HWND now reports the right DPI. Recompute
            // the geometry that was first sized with the primary monitor's DPI.
            UiTheme.FontDpi = UiNative.WindowDpi(Handle);
            ApplyMenuGeometry();
        }

        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            UiTheme.FontDpi = UiNative.WindowDpi(Handle);
            // WinForms applies the suggested rectangle in base.OnDpiChanged and a
            // deferred WM_WINDOWPOSCHANGED re-adds the old frame metrics after
            // this returns. Re-assert the design-derived size on the next paint
            // as well, so the rows always fill the menu exactly.
            ApplyMenuGeometry();
            Invalidate(true);
        }

        private void ApplyMenuGeometry()
        {
            var desired = DesiredClientSize;
            if (ClientSize != desired)
                ClientSize = desired;
            var area = Screen.FromControl(this).WorkingArea;
            var x = Math.Clamp(Left, area.Left + Px(8), Math.Max(area.Left + Px(8), area.Right - Width - Px(8)));
            var y = Math.Clamp(Top, area.Top + Px(8), Math.Max(area.Top + Px(8), area.Bottom - Height - Px(8)));
            if (Location != new Point(x, y))
                Location = new Point(x, y);
        }

        public void ShowAtCursor()
        {
            var point = Control.MousePosition;
            var screen = Screen.FromPoint(point).WorkingArea;
            var x = Math.Min(point.X, screen.Right - Width - Px(8));
            var y = Math.Min(point.Y, screen.Bottom - Height - Px(8));
            Location = new Point(Math.Max(screen.Left + Px(8), x), Math.Max(screen.Top + Px(8), y));
            Show();
        }

        public void ShowUnder(Control anchor)
        {
            var screen = Screen.FromControl(anchor).WorkingArea;
            var x = Math.Min(anchor.PointToScreen(Point.Empty).X, screen.Right - Width - Px(8));
            var y = anchor.PointToScreen(new Point(0, anchor.Height + Px(5))).Y;
            if (y + Height > screen.Bottom)
                y = anchor.PointToScreen(Point.Empty).Y - Height - Px(5);
            Location = new Point(Math.Max(screen.Left + Px(8), x), Math.Max(screen.Top + Px(8), y));
            Show();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0014) { m.Result = nint.Zero; return; }
            base.WndProc(ref m);
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            // Last line of defence: WinForms can resize a borderless Form after
            // OnHandleCreated/OnDpiChanged via WM_WINDOWPOSCHANGED. Re-assert the
            // exact content height here so no empty band appears under the last
            // item. This sets the same design-derived size, not a pixel patch.
            var desired = DesiredClientSize;
            if (ClientSize != desired)
            {
                ClientSize = desired;
                return;
            }
            var g = e.Graphics;
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;

            var itemHeight = ItemPx;
            var padding = PaddingPx;
            var iconSize = Px(16);
            var iconLeft = Px(9);
            var textLeft = Px(36);
            for (var i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                var rect = new Rectangle(Px(5), padding + i * itemHeight,
                    ClientSize.Width - Px(11), itemHeight - Px(2));
                if (entry.Separator)
                {
                    using var line = new Pen(UiTheme.Border);
                    g.DrawLine(line, rect.Left + Px(12), rect.Top + rect.Height / 2,
                        rect.Right - Px(12), rect.Top + rect.Height / 2);
                    continue;
                }
                var iconRect = new Rectangle(rect.Left + iconLeft, rect.Top, iconSize, rect.Height);
                if (!string.IsNullOrEmpty(entry.IconSvg))
                    UiTheme.DrawIcon(g, entry.IconSvg, UiTheme.Text, iconRect, 15);
                else if (entry.Checked)
                    UiTheme.DrawIcon(g, UiIcons.Check, UiTheme.Text,
                        new Rectangle(iconRect.X, iconRect.Y, iconSize, iconRect.Height), 16);
                UiTheme.DrawText(g, entry.Text, UiTheme.Font,
                    new Rectangle(rect.Left + textLeft, rect.Top,
                        Math.Max(1, rect.Width - textLeft - Px(6)), rect.Height),
                    UiTheme.Text, UiTheme.TextFlags | TextFormatFlags.Left);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var index = (e.Y - PaddingPx) / ItemPx;
            if (index >= 0 && index < _entries.Count && !_entries[index].Separator)
            {
                if (index != _hover) { _hover = index; Invalidate(); }
            }
            else if (_hover != -1) { _hover = -1; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hover = -1;
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            var index = (e.Y - PaddingPx) / ItemPx;
            if (index < 0 || index >= _entries.Count || _entries[index].Separator) return;
            var action = _entries[index].Action;
            Close();
            action?.Invoke();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (!IsDisposed && !_opening)
                BeginInvoke(new Action(() => { if (!IsDisposed) Close(); }));
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape) Close();
        }
    }

    private enum UiDialogIcon { None, Info, Success, Warning, Error }
    private enum UiDialogButtons { Ok, OkCancel, YesNo }

    private static class UiDialog
    {
        public static DialogResult Show(string message, string title = "Activity Agent", UiDialogIcon icon = UiDialogIcon.Info)
        {
            using var form = new UiDialogForm(message, title, UiDialogButtons.Ok, icon);
            return form.ShowDialog(Form.ActiveForm);
        }

        public static bool Confirm(string message, string title = "Activity Agent", UiDialogIcon icon = UiDialogIcon.Warning)
        {
            using var form = new UiDialogForm(message, title, UiDialogButtons.YesNo, icon);
            return form.ShowDialog(Form.ActiveForm) == DialogResult.Yes;
        }
    }

    private sealed class UiDialogForm : AcrylicSettingsForm
    {
        private readonly UiDialogIcon _icon;
        private readonly UiButton _primary;
        private readonly UiButton? _secondary;
        private readonly int _bodyTop;
        private readonly int _buttonTop;
        private readonly Size _designSize;

        // Native message boxes carry a close button and nothing else: a fixed
        // modal dialog has no meaningful minimized or maximized state, and a
        // minimize box without a taskbar button would hide it for good.
        protected override bool ShowMinMaxButtons => false;

        public UiDialogForm(string message, string title, UiDialogButtons buttons, UiDialogIcon icon)
        {
            _icon = icon;
            // Everything below is expressed in 96-DPI design pixels; the window's
            // single Scale pass converts it, so the dialog keeps one margin for the
            // icon, the text and the buttons at every monitor scale.
            const int margin = 20;
            const int width = 452;
            const int caption = 32;
            const int buttonHeight = 34;
            using var g = CreateGraphics();
            var factor = Math.Max(1f, UiTheme.FontDpi / 96f);
            var textWidth = width - margin * 2;
            var textFlags = UiTheme.TextFlags | TextFormatFlags.WordBreak | TextFormatFlags.Left;
            var measured = UiTheme.MeasureText(g, message, UiTheme.Font,
                (int)Math.Round(textWidth * factor), textFlags);
            // Measured with the exact GDI+ format DrawText uses. Two design
            // pixels of slack cover grid-fit hinting on the final line.
            var textHeight = (int)Math.Ceiling(measured.Height / factor) + 2;
            // The button flows directly under the text; nothing reserves extra
            // vertical space, so the dialog hugs its content.
            _designSize = new Size(width, caption + 14 + textHeight + 16 + buttonHeight + 14);
            Size = _designSize;
            DesignSize = _designSize;
            _buttonTop = caption + 14 + textHeight + 16;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false;
            MaximizeBox = false;
            SetTitle(title, "", icon == UiDialogIcon.Error ? UiIcons.Warning : UiIcons.InfoCircle);

            _bodyTop = caption + 14;
            var label = new UiLabel(message)
            {
                // AutoSize would discard the wrap width below and stretch the
                // dialog content past its own edge.
                AutoSize = false,
                Bounds = new Rectangle(margin, _bodyTop, textWidth, textHeight + 6)
            };
            Controls.Add(label);

            var primaryText = buttons == UiDialogButtons.YesNo ? "是" : "确定";
            _primary = new UiButton(primaryText) { Primary = true, DialogResult = DialogResult.None };
            Controls.Add(_primary);
            _primary.Click += (_, _) =>
            {
                DialogResult = buttons == UiDialogButtons.YesNo ? DialogResult.Yes : DialogResult.OK;
                Close();
            };

            if (buttons != UiDialogButtons.Ok)
            {
                var secondaryText = buttons == UiDialogButtons.YesNo ? "否" : "取消";
                _secondary = new UiButton(secondaryText) { Ghost = true };
                _secondary.Click += (_, _) =>
                {
                    DialogResult = DialogResult.Cancel;
                    Close();
                };
                Controls.Add(_secondary);
            }
            else
            {
                _secondary = null;
            }

            Resize += (_, _) => { if (!AcrylicSettingsForm.IsScaling) LayoutButtons(); };
        }

        private void LayoutButtons()
        {
            var bottom = S(_buttonTop);
            _primary.Location = new Point(ClientSize.Width - _primary.Width - S(20), bottom);
            if (_secondary is not null)
                _secondary.Location = new Point(_primary.Left - _secondary.Width - S(10), bottom);
        }

        // The tree is scaled after the constructor has run, so the offsets above
        // have to be recomputed with the scaled metrics.
        protected override void OnDpiScaled()
        {
            Size = new Size(S(_designSize.Width), S(_designSize.Height));
            LayoutButtons();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter) { _primary.PerformClick(); e.SuppressKeyPress = true; }
            else if (e.KeyCode == Keys.Escape)
            {
                if (_secondary is not null) _secondary.PerformClick();
                else { DialogResult = DialogResult.OK; Close(); }
                e.SuppressKeyPress = true;
            }
            else base.OnKeyDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            // No second icon in the body: a window carries exactly one, the one
            // in its title bar.
        }
    }

    private sealed record TrayPopupEntry(
        string Text,
        string IconSvg = "",
        Action? Action = null,
        bool IsChecked = false,
        bool IsDanger = false,
        bool IsSeparator = false,
        bool IsHeader = false,
        string Subtitle = "")
    {
        public static TrayPopupEntry Header(string title) =>
            new(title, IsHeader: true);

        public static TrayPopupEntry Separator() => new("", IsSeparator: true);
    }

    /// <summary>
    /// Line icons for the tray menu, inlined as SVG (Feather Icons, MIT License — https://feathericons.com).
    /// Rasterized at runtime with Svg.NET so they stay crisp at any DPI.
    /// </summary>
    private static class MenuIcons
    {
        private const string SvgTemplate =
            "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 24 24\" fill=\"none\" " +
            "stroke=\"currentColor\" stroke-width=\"2\" stroke-linecap=\"round\" stroke-linejoin=\"round\">{0}</svg>";

        private static string Icon(string body) => string.Format(SvgTemplate, body);

        public static readonly string Power = @"<svg xmlns=""http://www.w3.org/2000/svg"" viewBox=""0 0 24 24"" fill=""currentColor""><path d=""M14.6673 6.45559C11.8506 5.46224 8.59281 6.09335 6.34299 8.34317C3.83207 10.8541 3.33793 14.6211 4.86596 17.6258C4.96827 17.827 5.22125 18 5.58229 18H18.4174C18.7786 18 19.0314 17.8271 19.1336 17.626C20.1295 15.6679 20.2671 13.3822 19.5443 11.3326C19.3606 10.8118 19.6339 10.2406 20.1548 10.0569C20.6756 9.87326 21.2467 10.1466 21.4304 10.6674C22.3334 13.2278 22.1627 16.0818 20.9163 18.5327C20.4136 19.5212 19.3908 20 18.4174 20H5.58229C4.60872 20 3.58589 19.5209 3.08324 18.5324C1.17431 14.7786 1.7877 10.07 4.92878 6.92895C7.74343 4.1143 11.8172 3.32971 15.3324 4.56945C15.8533 4.75314 16.1266 5.32427 15.9429 5.84512C15.7592 6.36596 15.1881 6.63928 14.6673 6.45559Z"" fill=""currentColor""></path><path d=""M10.5852 12.5871C12.267 10.9052 15.7269 9.2234 17.0882 8.59876C17.2933 8.50465 17.4962 8.70753 17.4021 8.91264C16.7774 10.2739 15.0954 13.7336 13.4135 15.4154C12.7064 16.1225 11.3317 16.162 10.5853 15.4156C9.83885 14.6691 9.87808 13.2942 10.5852 12.5871Z"" fill=""currentColor""></path></svg>";

        public static readonly string Settings = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor""><path d=""M7.84657 3L16 3C18.2091 3 20 4.79086 20 7C20 7.55229 19.5523 8 19 8C18.4477 8 18 7.55229 18 7C18 5.89543 17.1046 5 16 5H7.89C6.99007 5 6.37829 5.00086 5.90627 5.04132C5.44682 5.08071 5.21316 5.15199 5.05029 5.23987C4.70688 5.42517 4.42517 5.70688 4.23987 6.05029C4.15199 6.21316 4.08071 6.44682 4.04132 6.90627C4.00086 7.37829 4 7.99007 4 8.89V15C4 16.1046 4.89543 17 6 17C6.55229 17 7 17.4477 7 18C7 18.5523 6.55229 19 6 19C3.79086 19 2 17.2091 2 15L2 8.84657C1.99999 8.00092 1.99997 7.30302 2.04863 6.73544C2.0992 6.1456 2.20782 5.60455 2.47975 5.10058C2.85034 4.41375 3.41375 3.85034 4.10058 3.47975C4.60455 3.20782 5.1456 3.0992 5.73544 3.04863C6.30302 2.99997 7.00092 2.99999 7.84657 3ZM14.5606 11H17.4394C18.0359 11 18.543 11 18.9592 11.034C19.3963 11.0697 19.8204 11.1478 20.2255 11.3542C20.837 11.6658 21.3342 12.163 21.6458 12.7745C21.8522 13.1797 21.9303 13.6037 21.966 14.0408C22 14.457 22 14.9641 22 15.5606V16.4395C22 17.0359 22 17.543 21.966 17.9592C21.9303 18.3963 21.8522 18.8204 21.6458 19.2255C21.3342 19.837 20.837 20.3342 20.2255 20.6458C19.8204 20.8522 19.3963 20.9303 18.9592 20.966C18.543 21 18.0359 21 17.4395 21H14.5606C13.9641 21 13.457 21 13.0408 20.966C12.6037 20.9303 12.1797 20.8522 11.7745 20.6458C11.163 20.3342 10.6658 19.837 10.3542 19.2255C10.1478 18.8204 10.0697 18.3963 10.034 17.9592C9.99997 17.543 9.99998 17.0359 10 16.4394V15.5606C9.99998 14.9641 9.99997 14.457 10.034 14.0408C10.0697 13.6037 10.1478 13.1797 10.3542 12.7745C10.6658 12.163 11.163 11.6658 11.7745 11.3542C12.1797 11.1478 12.6037 11.0697 13.0408 11.034C13.457 11 13.9641 11 14.5606 11ZM13.2036 13.0273C12.8903 13.0529 12.7587 13.0974 12.6825 13.1362C12.4473 13.2561 12.2561 13.4473 12.1362 13.6825C12.0974 13.7587 12.0529 13.8903 12.0273 14.2036C12.0008 14.5287 12 14.9534 12 15.6V16.4C12 17.0466 12.0008 17.4713 12.0273 17.7964C12.0529 18.1097 12.0974 18.2413 12.1362 18.3175C12.2561 18.5527 12.4473 18.7439 12.6825 18.8638C12.7587 18.9026 12.8903 18.9471 13.2036 18.9727C13.5287 18.9992 13.9534 19 14.6 19H17.4C18.0466 19 18.4713 18.9992 18.7964 18.9727C19.1097 18.9471 19.2413 18.9026 19.3175 18.8638C19.5527 18.7439 19.7439 18.5527 19.8638 18.3175C19.9026 18.2413 19.9471 18.1097 19.9727 17.7964C19.9992 17.4713 20 17.0466 20 16.4V15.6C20 14.9534 19.9992 14.5287 19.9727 14.2036C19.9471 13.8903 19.9026 13.7587 19.8638 13.6825C19.7439 13.4473 19.5527 13.2561 19.3175 13.1362C19.2413 13.0974 19.1097 13.0529 18.7964 13.0273C18.4713 13.0008 18.0466 13 17.4 13H14.6C13.9534 13 13.5287 13.0008 13.2036 13.0273Z"" fill=""currentColor""></path></svg>";

        public static readonly string Image = @"<svg xmlns=""http://www.w3.org/2000/svg"" viewBox=""0 0 24 24"" fill=""currentColor""><path d=""M15.6729 3.91287C16.8918 2.69392 18.8682 2.69392 20.0871 3.91287C21.3061 5.13182 21.3061 7.10813 20.0871 8.32708L14.1499 14.2643C13.3849 15.0293 12.3925 15.5255 11.3215 15.6785L9.14142 15.9899C8.82983 16.0344 8.51546 15.9297 8.29289 15.7071C8.07033 15.4845 7.96554 15.1701 8.01005 14.8586L8.32149 12.6785C8.47449 11.6075 8.97072 10.615 9.7357 9.85006L15.6729 3.91287ZM18.6729 5.32708C18.235 4.88918 17.525 4.88918 17.0871 5.32708L11.1499 11.2643C10.6909 11.7233 10.3932 12.3187 10.3014 12.9613L10.1785 13.8215L11.0386 13.6986C11.6812 13.6068 12.2767 13.3091 12.7357 12.8501L18.6729 6.91287C19.1108 6.47497 19.1108 5.76499 18.6729 5.32708ZM11 3.99929C11.0004 4.55157 10.5531 4.99963 10.0008 5.00007C9.00227 5.00084 8.29769 5.00827 7.74651 5.06064C7.20685 5.11191 6.88488 5.20117 6.63803 5.32695C6.07354 5.61457 5.6146 6.07351 5.32698 6.63799C5.19279 6.90135 5.10062 7.24904 5.05118 7.8542C5.00078 8.47105 5 9.26336 5 10.4V13.6C5 14.7366 5.00078 15.5289 5.05118 16.1457C5.10062 16.7509 5.19279 17.0986 5.32698 17.3619C5.6146 17.9264 6.07354 18.3854 6.63803 18.673C6.90138 18.8072 7.24907 18.8993 7.85424 18.9488C8.47108 18.9992 9.26339 19 10.4 19H13.6C14.7366 19 15.5289 18.9992 16.1458 18.9488C16.7509 18.8993 17.0986 18.8072 17.362 18.673C17.9265 18.3854 18.3854 17.9265 18.673 17.3619C18.7988 17.1151 18.8881 16.7931 18.9393 16.2535C18.9917 15.7023 18.9991 14.9977 18.9999 13.9992C19.0003 13.4469 19.4484 12.9995 20.0007 13C20.553 13.0004 21.0003 13.4485 20.9999 14.0007C20.9991 14.9789 20.9932 15.7808 20.9304 16.4426C20.8664 17.116 20.7385 17.7136 20.455 18.2699C19.9757 19.2107 19.2108 19.9756 18.27 20.455C17.6777 20.7568 17.0375 20.8826 16.3086 20.9421C15.6008 21 14.7266 21 13.6428 21H10.3572C9.27339 21 8.39925 21 7.69138 20.9421C6.96253 20.8826 6.32234 20.7568 5.73005 20.455C4.78924 19.9756 4.02433 19.2107 3.54497 18.2699C3.24318 17.6776 3.11737 17.0374 3.05782 16.3086C2.99998 15.6007 2.99999 14.7266 3 13.6428V10.3572C2.99999 9.27337 2.99998 8.39922 3.05782 7.69134C3.11737 6.96249 3.24318 6.3223 3.54497 5.73001C4.02433 4.7892 4.78924 4.0243 5.73005 3.54493C6.28633 3.26149 6.88399 3.13358 7.55735 3.06961C8.21919 3.00673 9.02103 3.00083 9.99922 3.00007C10.5515 2.99964 10.9996 3.447 11 3.99929Z"" fill=""currentColor""></path></svg>";

        public static readonly string Refresh = @"<svg xmlns=""http://www.w3.org/2000/svg"" viewBox=""0 0 24 24"" fill=""currentColor""><path d=""M3.06956 10.8763C3.6233 6.43564 7.40965 3 12 3C14.2823 3 16.4028 3.85067 18.0118 5.25439V4C18.0118 3.44772 18.4595 3 19.0118 3C19.5641 3 20.0118 3.44772 20.0118 4V8C20.0118 8.55228 19.5641 9 19.0118 9H15C14.4477 9 14 8.55228 14 8C14 7.44772 14.4477 7 15 7H16.9571C15.6756 5.76379 13.9101 5 12 5C8.43107 5 5.48465 7.67174 5.05419 11.1237C4.98585 11.6718 4.48617 12.0607 3.93813 11.9923C3.39009 11.924 3.00122 11.4243 3.06956 10.8763ZM20.0618 12.0077C20.6099 12.076 20.9987 12.5757 20.9304 13.1237C20.3767 17.5644 16.5903 21 12 21C9.72321 21 7.6076 20.1535 5.99998 18.7559V20C5.99998 20.5523 5.55226 21 4.99998 21C4.44769 21 3.99998 20.5523 3.99998 20V16C3.99998 15.4477 4.44769 15 4.99998 15H8.99998C9.55226 15 9.99998 15.4477 9.99998 16C9.99998 16.5523 9.55226 17 8.99998 17H7.04283C8.32432 18.2362 10.0899 19 12 19C15.5689 19 18.5153 16.3283 18.9458 12.8763C19.0141 12.3282 19.5138 11.9393 20.0618 12.0077Z"" fill=""currentColor""></path></svg>";

        public static readonly string List = @"<svg xmlns=""http://www.w3.org/2000/svg"" viewBox=""0 0 24 24"" fill=""currentColor""><g fill-rule=""evenodd"" clip-rule=""evenodd""><path d=""M8 10a1 1 0 0 1 1-1h6a1 1 0 0 1 0 2H9a1 1 0 0 1-1-1Zm0 4a1 1 0 0 1 1-1h4a1 1 0 1 1 0 2H9a1 1 0 0 1-1-1Z""></path><path d=""M14.724 4.055c-.203-.049-.43-.055-1.212-.055H9.3c-.857 0-1.439 0-1.889.038-.438.035-.663.1-.819.18a2 2 0 0 0-.874.874c-.08.156-.145.38-.18.82C5.5 6.361 5.5 6.942 5.5 7.8v8.4c0 .857 0 1.439.038 1.889.035.438.1.663.18.819a2 2 0 0 0 .874.874c.156.08.38.145.819.18C7.861 20 8.443 20 9.3 20h5.4c.857 0 1.439 0 1.889-.038.438-.035.663-.1.819-.18a2 2 0 0 0 .874-.874c.08-.156.145-.38.18-.819.037-.45.038-1.032.038-1.889V8.988c0-.781-.006-1.009-.055-1.212-.05-.204-.13-.4-.24-.578-.109-.179-.265-.344-.818-.897l-1.188-1.188c-.553-.552-.718-.709-.897-.818a2.002 2.002 0 0 0-.578-.24ZM13.614 2c.635 0 1.114 0 1.577.11a4 4 0 0 1 1.156.48c.406.248.745.588 1.194 1.037l.072.072 1.188 1.188.072.072c.45.449.789.788 1.038 1.194a4 4 0 0 1 .479 1.156c.11.463.11.942.11 1.577v7.355c0 .805 0 1.47-.044 2.01-.046.563-.145 1.08-.392 1.565a4 4 0 0 1-1.748 1.748c-.485.247-1.002.346-1.564.392-.541.044-1.206.044-2.01.044H9.258c-.805 0-1.47 0-2.01-.044-.563-.046-1.08-.145-1.565-.392a4 4 0 0 1-1.748-1.748c-.247-.485-.346-1.002-.392-1.564-.044-.541-.044-1.206-.044-2.01V7.758c0-.805 0-1.47.044-2.01.046-.563.145-1.08.392-1.565a4 4 0 0 1 1.748-1.748c.485-.247 1.002-.346 1.564-.392C7.79 2 8.454 2 9.258 2h4.356Z""></path></g></svg>";

        public static readonly string Logout = @"<svg xmlns=""http://www.w3.org/2000/svg"" viewBox=""0 0 24 24"" fill=""currentColor""><path d=""M8.7587 3L10 3C10.5523 3 11 3.44772 11 4C11 4.55229 10.5523 5 10 5H8.8C7.94342 5 7.36113 5.00078 6.91104 5.03755C6.47262 5.07337 6.24842 5.1383 6.09202 5.21799C5.7157 5.40973 5.40973 5.7157 5.21799 6.09202C5.1383 6.24842 5.07337 6.47262 5.03755 6.91104C5.00078 7.36113 5 7.94342 5 8.8V15.2C5 16.0566 5.00078 16.6389 5.03755 17.089C5.07337 17.5274 5.1383 17.7516 5.21799 17.908C5.40973 18.2843 5.7157 18.5903 6.09202 18.782C6.24842 18.8617 6.47262 18.9266 6.91104 18.9624C7.36113 18.9992 7.94342 19 8.8 19H10C10.5523 19 11 19.4477 11 20C11 20.5523 10.5523 21 10 21H8.75868C7.95372 21 7.28936 21 6.74817 20.9558C6.18608 20.9099 5.66937 20.8113 5.18404 20.564C4.43139 20.1805 3.81947 19.5686 3.43597 18.816C3.18868 18.3306 3.09012 17.8139 3.04419 17.2518C2.99998 16.7106 2.99999 16.0463 3 15.2413V8.7587C2.99999 7.95373 2.99998 7.28937 3.04419 6.74817C3.09012 6.18608 3.18868 5.66937 3.43597 5.18404C3.81947 4.43139 4.43139 3.81947 5.18404 3.43597C5.66937 3.18868 6.18608 3.09012 6.74817 3.04419C7.28937 2.99998 7.95373 2.99999 8.7587 3ZM15.2929 7.29289C15.6834 6.90237 16.3166 6.90237 16.7071 7.29289L20.7071 11.2929C21.0976 11.6834 21.0976 12.3166 20.7071 12.7071L16.7071 16.7071C16.3166 17.0976 15.6834 17.0976 15.2929 16.7071C14.9024 16.3166 14.9024 15.6834 15.2929 15.2929L17.5858 13H11C10.4477 13 10 12.5523 10 12C10 11.4477 10.4477 11 11 11H17.5858L15.2929 8.70711C14.9024 8.31658 14.9024 7.68342 15.2929 7.29289Z"" fill=""currentColor""></path></svg>";

        public static readonly string Check = @"<svg xmlns=""http://www.w3.org/2000/svg"" width=""1em"" height=""1em"" viewBox=""0 0 24 24"" fill=""currentColor""><path d=""M8.7587 3H15.2413C16.0463 2.99999 16.7106 2.99998 17.2518 3.04419C17.8139 3.09012 18.3306 3.18868 18.816 3.43597C19.5686 3.81947 20.1805 4.43139 20.564 5.18404C20.8113 5.66937 20.9099 6.18608 20.9558 6.74817C21 7.28936 21 7.95372 21 8.75868V15.2413C21 16.0463 21 16.7106 20.9558 17.2518C20.9099 17.8139 20.8113 18.3306 20.564 18.816C20.1805 19.5686 19.5686 20.1805 18.816 20.564C18.3306 20.8113 17.8139 20.9099 17.2518 20.9558C16.7106 21 16.0463 21 15.2413 21H8.75868C7.95372 21 7.28936 21 6.74817 20.9558C6.18608 20.9099 5.66937 20.8113 5.18404 20.564C4.43139 20.1805 3.81947 19.5686 3.43597 18.816C3.18868 18.3306 3.09012 17.8139 3.04419 17.2518C2.99998 16.7106 2.99999 16.0463 3 15.2413V8.7587C2.99999 7.95373 2.99998 7.28937 3.04419 6.74817C3.09012 6.18608 3.18868 5.66937 3.43597 5.18404C3.81947 4.43139 4.43139 3.81947 5.18404 3.43597C5.66937 3.18868 6.18608 3.09012 6.74817 3.04419C7.28937 2.99998 7.95373 2.99999 8.7587 3ZM6.91104 5.03755C6.47262 5.07337 6.24842 5.1383 6.09202 5.21799C5.7157 5.40973 5.40973 5.7157 5.21799 6.09202C5.1383 6.24842 5.07337 6.47262 5.03755 6.91104C5.00078 7.36113 5 7.94342 5 8.8V15.2C5 16.0566 5.00078 16.6389 5.03755 17.089C5.07337 17.5274 5.1383 17.7516 5.21799 17.908C5.40973 18.2843 5.7157 18.5903 6.09202 18.782C6.24842 18.8617 6.47262 18.9266 6.91104 18.9624C7.36113 18.9992 7.94342 19 8.8 19H15.2C16.0566 19 16.6389 18.9992 17.089 18.9624C17.5274 18.9266 17.7516 18.8617 17.908 18.782C18.2843 18.5903 18.5903 18.2843 18.782 17.908C18.8617 17.7516 18.9266 17.5274 18.9624 17.089C18.9992 16.6389 19 16.0566 19 15.2V8.8C19 7.94342 18.9992 7.36113 18.9624 6.91104C18.9266 6.47262 18.8617 6.24842 18.782 6.09202C18.5903 5.7157 18.2843 5.40973 17.908 5.21799C17.7516 5.1383 17.5274 5.07337 17.089 5.03755C16.6389 5.00078 16.0566 5 15.2 5H8.8C7.94342 5 7.36113 5.00078 6.91104 5.03755ZM16.3255 7.93219C16.7772 8.25003 16.8856 8.87383 16.5678 9.32549L11.8178 16.0755C11.6431 16.3237 11.3652 16.4792 11.0623 16.4981C10.7593 16.517 10.4642 16.3973 10.2601 16.1727L7.76006 13.4227C7.38855 13.014 7.41867 12.3816 7.82733 12.0101C8.23599 11.6386 8.86843 11.6687 9.23994 12.0773L10.9004 13.9039L14.9322 8.17451C15.25 7.72285 15.8738 7.61436 16.3255 7.93219Z"" fill=""currentColor""></path></svg>";
    }

    /// <summary>
    /// TranslucentTB-style tray menu: acrylic backdrop, 8px rounded corners, SVG line icons,
    /// blur-behind with a whisper of neutral tint, 8px rounded corners, SVG line icons,
    /// </summary>
    private sealed class TrayPopupForm : Form
    {
        private const int DwmwaWindowCornerPreference = 33;
        private const int DwmwcpRound = 2;
        private const int AccentEnableBlurBehind = 3;
        private const int WcaAccentPolicy = 19;

        private const int MenuWidth = 220;
        private const int ItemHeight = 36;
        private const int SeparatorHeight = 5;
        private const int HeaderHeight = 40;
        private const int OuterPadding = 5;
        private const int IconSize = 16;

        private const int OpenAnimDurationMs = 280;
        private const int CloseAnimDurationMs = 105;
        private const int ExitAnimDurationMs = 65;
        private const int AnimTravelPx = 40;

        private readonly IReadOnlyList<TrayPopupEntry> _items;
        private readonly List<Rectangle> _itemBounds = new();
        private readonly Dictionary<string, Bitmap> _iconCache = new();
        private readonly bool _isLight;
        private int _layoutDpi;
        private Font _titleFont = null!;
        private Font _rowFont = null!;
        private Font _subtitleFont = null!;
        private int _hoveredIndex = -1;
        private int _pressedIndex = -1;

        private System.Windows.Forms.Timer? _animTimer;
        private int _animStartX;
        private int _animEndX;
        private int _animStartY;
        private int _animEndY;
        private long _animStartTicks;
        private bool _isClosing;
        private bool _isOpening;
        private bool _isFastClosing;
        private Action? _afterClose;
        private TaskbarEdge _taskbarEdge;

        private enum TaskbarEdge
        {
            None,
            Top,
            Bottom,
            Left,
            Right
        }

        private Color TintColor => UiTheme.AcrylicSurface;
        // Text and SVG icons always share the exact theme ink: black in light
        // mode, white in dark mode.
        private Color TextColor => UiTheme.Text;
        private Color MutedColor => UiTheme.Muted;
        private Color IconColor => UiTheme.Text;
        private Color HoverColor => _isLight
            ? Color.FromArgb(12, 0, 0, 0)
            : Color.FromArgb(20, 255, 255, 255);
        private Color PressedColor => _isLight
            ? Color.FromArgb(22, 0, 0, 0)
            : Color.FromArgb(32, 255, 255, 255);
        private Color SeparatorColor => _isLight
            ? Color.FromArgb(20, 0, 0, 0)
            : Color.FromArgb(20, 255, 255, 255);
        private Color DangerColor => _isLight
            ? Color.FromArgb(185, 52, 62)
            : Color.FromArgb(255, 128, 136);

        // GetDpiForWindow matches the HDC GDI+ paints with; DeviceDpi is a cache
        // that can still hold the old scale when WM_DPICHANGED arrives.
        private int CurrentDpi
        {
            get
            {
                var windowDpi = IsHandleCreated ? UiNative.WindowDpi(Handle) : 0;
                return windowDpi > 0 ? windowDpi : Math.Max(96, DeviceDpi);
            }
        }
        private float DpiScale => CurrentDpi / 96f;
        private int Px(float logicalPixels) => Math.Max(1, (int)Math.Round(logicalPixels * DpiScale));

        public TrayPopupForm(IReadOnlyList<TrayPopupEntry> items)
        {
            _items = items;
            _isLight = IsWindowsLightTheme();

            Text = "Activity Agent";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            // This form is entirely custom-drawn. Disable WinForms autoscaling and scale
            // every pixel-based metric together, so layout is never scaled twice.
            AutoScaleMode = AutoScaleMode.None;
            BackColor = _isLight ? Color.FromArgb(250, 250, 250) : Color.FromArgb(30, 30, 30);
            DoubleBuffered = true;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            UpdateDpiLayout();
        }

        private void UpdateDpiLayout()
        {
            var dpi = CurrentDpi;
            UiTheme.FontDpi = dpi;
            var scale = dpi / 96f;
            var desired = new Size(Math.Max(1, (int)Math.Round(MenuWidth * scale)), CalculateHeight(_items, scale));
            // base.OnDpiChanged resizes the window before this runs, so a DPI that
            // is numerically unchanged can still leave stale geometry behind.
            // Rebuild whenever the DPI OR the design-derived size differs.
            if (_layoutDpi == dpi && ClientSize == desired)
                return;

            _layoutDpi = dpi;
            var oldTitleFont = _titleFont;
            var oldRowFont = _rowFont;
            var oldSubtitleFont = _subtitleFont;
            _titleFont = new Font("Segoe UI", 10.5f * dpi / 72f, FontStyle.Bold, GraphicsUnit.Pixel);
            _rowFont = new Font("Segoe UI", 9.5f * dpi / 72f, FontStyle.Regular, GraphicsUnit.Pixel);
            _subtitleFont = new Font("Segoe UI", 8.5f * dpi / 72f, FontStyle.Regular, GraphicsUnit.Pixel);
            Font = _rowFont;
            oldTitleFont?.Dispose();
            oldRowFont?.Dispose();
            oldSubtitleFont?.Dispose();

            ClientSize = desired;
            _itemBounds.Clear();
            _itemBounds.AddRange(CalculateBounds(_items, scale, ClientSize.Width));

            foreach (var bitmap in _iconCache.Values)
                bitmap.Dispose();
            _iconCache.Clear();
            Invalidate();
        }

        private static bool IsWindowsLightTheme()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                return Convert.ToInt32(key?.GetValue("AppsUseLightTheme", 1) ?? 1) != 0;
            }
            catch { return true; }
        }

        private static int ScaleMetric(int value, float scale) => Math.Max(1, (int)Math.Round(value * scale));

        private static int CalculateHeight(IReadOnlyList<TrayPopupEntry> items, float scale)
        {
            var padding = ScaleMetric(OuterPadding, scale);
            var height = padding * 2;
            foreach (var item in items)
                height += ScaleMetric(item.IsHeader ? HeaderHeight : item.IsSeparator ? SeparatorHeight : ItemHeight, scale);
            return height;
        }

        private static IEnumerable<Rectangle> CalculateBounds(IReadOnlyList<TrayPopupEntry> items, float scale, int width)
        {
            var padding = ScaleMetric(OuterPadding, scale);
            var y = padding;
            foreach (var item in items)
            {
                var height = ScaleMetric(item.IsHeader ? HeaderHeight : item.IsSeparator ? SeparatorHeight : ItemHeight, scale);
                yield return new Rectangle(padding, y, Math.Max(1, width - padding * 2), height);
                y += height;
            }
        }

        public void ShowAtCursor()
        {
            var cursor = Cursor.Position;
            var area = Screen.FromPoint(cursor).WorkingArea;

            // Put the not-yet-shown HWND on the cursor's monitor first. Its actual
            // per-monitor DPI is then available before we calculate the final geometry.
            var initialX = Math.Clamp(cursor.X - Width + Px(18), area.Left + Px(6), Math.Max(area.Left + Px(6), area.Right - Width - Px(6)));
            var initialY = Math.Clamp(cursor.Y - Height - Px(8), area.Top + Px(6), Math.Max(area.Top + Px(6), area.Bottom - Height - Px(6)));
            Location = new Point(initialX, initialY);
            _ = Handle;
            UpdateDpiLayout();

            var screen = Screen.FromPoint(cursor);
            area = screen.WorkingArea;
            _taskbarEdge = GetTaskbarEdge(screen.Bounds, area);
            var margin = Px(6);
            var minX = area.Left + margin;
            var maxX = Math.Max(minX, area.Right - Width - margin);
            var minY = area.Top + margin;
            var maxY = Math.Max(minY, area.Bottom - Height - margin);
            var x = Math.Clamp(cursor.X - Width + Px(18), minX, maxX);
            var y = Math.Clamp(cursor.Y - Height - Px(8), minY, maxY);

            switch (_taskbarEdge)
            {
                case TaskbarEdge.Bottom:
                    x = Math.Clamp(x, minX, maxX);
                    y = maxY;
                    break;
                case TaskbarEdge.Top:
                    y = minY;
                    break;
                case TaskbarEdge.Left:
                    x = minX;
                    break;
                case TaskbarEdge.Right:
                    x = maxX;
                    break;
            }

            _animEndX = x;
            _animEndY = y;
            _animStartX = x;
            _animStartY = y;
            var travel = Px(AnimTravelPx);
            switch (_taskbarEdge)
            {
                case TaskbarEdge.Top:
                    _animStartY -= travel;
                    break;
                case TaskbarEdge.Left:
                    _animStartX -= travel;
                    break;
                case TaskbarEdge.Right:
                    _animStartX += travel;
                    break;
                default:
                    _animStartY += travel;
                    break;
            }

            Location = new Point(_animStartX, _animStartY);
            StartAnimation(_animStartX, _animEndX, _animStartY, _animEndY, closing: false);
            Show();
            Activate();
        }

        private static TaskbarEdge GetTaskbarEdge(Rectangle screen, Rectangle workingArea)
        {
            var gaps = new[]
            {
                (Edge: TaskbarEdge.Top, Size: workingArea.Top - screen.Top),
                (Edge: TaskbarEdge.Bottom, Size: screen.Bottom - workingArea.Bottom),
                (Edge: TaskbarEdge.Left, Size: workingArea.Left - screen.Left),
                (Edge: TaskbarEdge.Right, Size: screen.Right - workingArea.Right)
            };
            var largestGap = gaps.MaxBy(gap => gap.Size);
            return largestGap.Size > 0 ? largestGap.Edge : TaskbarEdge.None;
        }

        public void CloseAnimated(Action? afterClose = null, bool fast = false)
        {
            if (IsDisposed || Disposing)
                return;

            if (_isClosing)
            {
                _afterClose += afterClose;
                return;
            }

            _isClosing = true;
            _isFastClosing = fast;
            _afterClose = afterClose;
            var endX = Left;
            var endY = Top;
            var travel = Px(AnimTravelPx);
            switch (_taskbarEdge)
            {
                case TaskbarEdge.Top:
                    endY -= travel;
                    break;
                case TaskbarEdge.Left:
                    endX -= travel;
                    break;
                case TaskbarEdge.Right:
                    endX += travel;
                    break;
                default:
                    endY += travel;
                    break;
            }
            StartAnimation(Left, endX, Top, endY, closing: true);
        }

        private void StartAnimation(int startX, int endX, int startY, int endY, bool closing)
        {
            _animTimer?.Stop();
            _animTimer?.Dispose();
            _isClosing = closing;
            _isOpening = !closing;
            if (!closing)
                _isFastClosing = false;
            _animStartX = startX;
            _animEndX = endX;
            _animStartY = startY;
            _animEndY = endY;
            _animStartTicks = DateTime.UtcNow.Ticks;
            _animTimer = new System.Windows.Forms.Timer { Interval = 15 };
            _animTimer.Tick += AnimTick;
            _animTimer.Start();
        }

        private void AnimTick(object? sender, EventArgs e)
        {
            if (IsDisposed || Disposing)
                return;

            var elapsedMs = (double)(DateTime.UtcNow.Ticks - _animStartTicks) / TimeSpan.TicksPerMillisecond;
            var duration = _isClosing
                ? _isFastClosing ? ExitAnimDurationMs : CloseAnimDurationMs
                : OpenAnimDurationMs;
            var t = Math.Min(1.0, elapsedMs / duration);
            if (t >= 1.0)
            {
                Location = new Point(_animEndX, _animEndY);
                StopAnimation();
                _isOpening = false;
                if (_isClosing)
                {
                    var afterClose = _afterClose;
                    _afterClose = null;
                    Close();
                    afterClose?.Invoke();
                }
                return;
            }

            var eased = _isClosing ? t * t * t : 1.0 - Math.Pow(1.0 - t, 3);
            Location = new Point(
                _animStartX + (int)Math.Round((_animEndX - _animStartX) * eased),
                _animStartY + (int)Math.Round((_animEndY - _animStartY) * eased));
        }

        private void StopAnimation()
        {
            _animTimer?.Stop();
            _animTimer?.Dispose();
            _animTimer = null;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            UpdateDpiLayout();

            // Use DWM's native rounded corners; do not use SetWindowRgn, which can
            // clip the window surface differently from the legacy blur surface.
            try
            {
                var corner = DwmwcpRound;
                _ = DwmSetWindowAttribute(Handle, DwmwaWindowCornerPreference, ref corner, sizeof(int));
            }
            catch { }

            // Keep the frame extension, but use only one blur implementation below.
            try
            {
                var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                _ = DwmExtendFrameIntoClientArea(Handle, ref margins);
            }
            catch { }
        }

        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            UpdateDpiLayout();

            // Keep an open menu inside the current work area after live DPI changes.
            if (Visible)
            {
                var area = Screen.FromControl(this).WorkingArea;
                var x = Math.Clamp(Left, area.Left + Px(6), Math.Max(area.Left + Px(6), area.Right - Width - Px(6)));
                var y = Math.Clamp(Top, area.Top + Px(6), Math.Max(area.Top + Px(6), area.Bottom - Height - Px(6)));
                Location = new Point(x, y);
                Invalidate();
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            ApplyBackdrop();
        }

        /// <summary>
        /// Stable legacy blur-behind only. The tint and border are painted exactly once
        /// by GDI+ above it; no DWMWA_SYSTEMBACKDROP_TYPE is enabled.
        /// </summary>
        private void ApplyBackdrop()
        {
            // Use the exact same DWM policy and tint variable as the settings
            // window and popup menus; no separate tray-only backdrop.
            UiNative.ApplyBlur(Handle);

            Log("TrayMenu blur: applied shared policy");
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // Let the DWM acrylic / system backdrop show through.
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            // As with the menu, WinForms can restore frame metrics after the
            // handle was created. Re-derive the size from the design values so
            // a scale switch never leaves dead space at the bottom.
            UpdateDpiLayout();
            var g = e.Graphics;
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            for (var i = 0; i < _items.Count; i++)
            {
                var item = _items[i];
                var bounds = _itemBounds[i];

                if (item.IsHeader)
                {
                    UiTheme.DrawText(g, item.Text, _titleFont,
                        new Rectangle(bounds.X + Px(10), bounds.Y, bounds.Width - Px(100), bounds.Height),
                        TextColor, UiTheme.TextFlags | TextFormatFlags.Left);

                    const string status = "运行中";
                    var statusWidth = Px(48);
                    var dotD = Px(7);
                    var dotX = bounds.Right - Px(14) - dotD;
                    var dotY = bounds.Top + (bounds.Height - dotD) / 2f;
                    using (var dot = new SolidBrush(Color.FromArgb(88, 190, 135)))
                        g.FillEllipse(dot, dotX, dotY, dotD, dotD);
                    UiTheme.DrawText(g, status, _subtitleFont,
                        new Rectangle(dotX - statusWidth - Px(6), bounds.Y, statusWidth, bounds.Height),
                        MutedColor, UiTheme.TextFlags | TextFormatFlags.Right);
                    continue;
                }

                if (item.IsSeparator)
                {
                    using var line = new Pen(SeparatorColor, 1f);
                    var y = bounds.Top + bounds.Height / 2f;
                    g.DrawLine(line, Px(12), y, Width - Px(12), y);
                    continue;
                }

                var highlight = i == _pressedIndex ? PressedColor
                    : i == _hoveredIndex ? HoverColor
                    : Color.Empty;
                if (highlight != Color.Empty)
                {
                    var inset = Px(2);
                    using var hoverPath = RoundedRect(new Rectangle(bounds.X + inset, bounds.Y + inset, bounds.Width - inset * 2, bounds.Height - inset * 2), Px(6));
                    using var hoverBrush = new SolidBrush(highlight);
                    g.FillPath(hoverBrush, hoverPath);
                }

                var isDanger = item.IsDanger;
                var iconSvg = item.IsChecked ? MenuIcons.Check : item.IconSvg;
                var iconColor = isDanger ? DangerColor : item.IsChecked ? TextColor : IconColor;
                if (!string.IsNullOrEmpty(iconSvg))
                {
                    var icon = GetIcon(iconSvg, iconColor);
                    var iconY = bounds.Top + (bounds.Height - icon.Height) / 2;
                    g.DrawImage(icon, bounds.X + Px(10), iconY, icon.Width, icon.Height);
                }

                UiTheme.DrawText(g, item.Text, _rowFont,
                    new Rectangle(bounds.X + Px(37), bounds.Y, Math.Max(1, bounds.Width - Px(52)), bounds.Height),
                    isDanger ? DangerColor : TextColor, UiTheme.TextFlags | TextFormatFlags.Left);
            }
        }

        /// <summary>Rasterizes an SVG icon at the current DPI and caches it per color.</summary>
        private Bitmap GetIcon(string svg, Color color)
        {
            var pixelSize = Math.Max(8, Px(IconSize));
            var key = svg + ":" + pixelSize + ":" + color.ToArgb();
            if (_iconCache.TryGetValue(key, out var cached))
                return cached;

            var colored = svg.Replace("currentColor",
                $"#{color.R:X2}{color.G:X2}{color.B:X2}", StringComparison.Ordinal);
            var bitmap = SvgDocument.FromSvg<SvgDocument>(colored).Draw(pixelSize, pixelSize);
            _iconCache[key] = bitmap;
            return bitmap;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var index = HitTest(e.Location);
            if (index != _hoveredIndex)
            {
                _hoveredIndex = index;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoveredIndex != -1 || _pressedIndex != -1)
            {
                _hoveredIndex = -1;
                _pressedIndex = -1;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                _pressedIndex = HitTest(e.Location);
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            _pressedIndex = -1;
            Invalidate();
            if (e.Button != MouseButtons.Left)
                return;

            var index = HitTest(e.Location);
            if (index < 0)
                return;
            var action = _items[index].Action;
            if (action is null)
                return;

            CloseAnimated(action, _items[index].IsDanger);
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (!IsDisposed && !_isOpening)
                BeginInvoke(new Action(() => CloseAnimated()));
        }

        private int HitTest(Point point)
        {
            for (var i = 0; i < _itemBounds.Count; i++)
                if (_itemBounds[i].Contains(point) && !_items[i].IsHeader && !_items[i].IsSeparator)
                    return i;
            return -1;
        }

        private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
        {
            var diameter = radius * 2;
            var path = new GraphicsPath();
            path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
            path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
            path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                StopAnimation();
                foreach (var bitmap in _iconCache.Values)
                    bitmap.Dispose();
                _iconCache.Clear();
                _titleFont.Dispose();
                _rowFont.Dispose();
                _subtitleFont.Dispose();
            }
            base.Dispose(disposing);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AccentPolicy
        {
            public int AccentState;
            public int AccentFlags;
            public int GradientColor;
            public int AnimationId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowCompositionAttributeData
        {
            public int Attribute;
            public nint Data;
            public int SizeOfData;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Margins
        {
            public int Left;
            public int Right;
            public int Top;
            public int Bottom;
        }

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int attributeValue, int attributeSize);

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmExtendFrameIntoClientArea(nint hwnd, ref Margins margins);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowCompositionAttribute(nint hwnd, ref WindowCompositionAttributeData data);
    }

    private static class ForegroundAppReader
    {
        [DllImport("user32.dll")]
        private static extern nint GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(nint hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(nint hWnd, StringBuilder lpString, int nMaxCount);

        public static ActivitySnapshot? Read(out bool pauseSession)
        {
            pauseSession = false;
            var hwnd = GetForegroundWindow();
            if (hwnd == 0) return null;

            var settings = Volatile.Read(ref _settings);
            var className = new StringBuilder(256);
            if (GetClassName(hwnd, className, className.Capacity) > 0 &&
                settings.ExcludedWindowClasses.Contains(className.ToString(), StringComparer.OrdinalIgnoreCase))
            {
                pauseSession = true;
                return null;
            }

            _ = GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0) return null;

            try
            {
                using var process = Process.GetProcessById((int)pid);
                var processName = process.ProcessName;
                if (settings.ExcludedProcesses.Contains(processName, StringComparer.OrdinalIgnoreCase) ||
                    string.Equals(processName, Process.GetCurrentProcess().ProcessName, StringComparison.OrdinalIgnoreCase))
                {
                    pauseSession = true;
                    return null;
                }

                // Window text is only inspected locally for app identification. It is never logged or transmitted.
                var titleBuffer = new StringBuilder(1024);
                _ = GetWindowText(hwnd, titleBuffer, titleBuffer.Capacity);
                var windowTitle = titleBuffer.ToString();
                var processMappings = settings.NameMappings
                    .Where(x => string.Equals(x.ProcessName, processName, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var mapping = processMappings
                    .Where(x => !string.IsNullOrWhiteSpace(x.WindowTitleContains) &&
                                windowTitle.Contains(x.WindowTitleContains, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(x => x.WindowTitleContains.Length)
                    .FirstOrDefault()
                    ?? processMappings.FirstOrDefault(x => string.IsNullOrWhiteSpace(x.WindowTitleContains));

                var appId = mapping is not null && !string.IsNullOrWhiteSpace(mapping.AppId)
                    ? mapping.AppId
                    : processName.ToLowerInvariant();
                var name = mapping is not null && !string.IsNullOrWhiteSpace(mapping.DisplayName)
                    ? mapping.DisplayName
                    : TryGetFileDescription(process) ?? processName;
                var category = mapping?.Category ?? DefaultCategoryForProcess(processName);

                return new ActivitySnapshot(appId, name, DateTimeOffset.UtcNow, category);
            }
            catch
            {
                // If Windows temporarily denies access, keep the previous normal app.
                return null;
            }
        }

        private static string? TryGetFileDescription(Process process)
        {
            try
            {
                var path = process.MainModule?.FileName;
                if (string.IsNullOrWhiteSpace(path)) return null;
                var description = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim();
                if (string.IsNullOrWhiteSpace(description) || description.Length > 120 ||
                    string.Equals(description, process.ProcessName, StringComparison.OrdinalIgnoreCase))
                    return null;
                return description;
            }
            catch
            {
                return null;
            }
        }
    }

}
