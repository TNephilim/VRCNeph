using System.Diagnostics;
using System.Drawing;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Photino.NET;
using OpenFileDialog = System.Windows.Forms.OpenFileDialog;
using DialogResult = System.Windows.Forms.DialogResult;

namespace VRCNeph;

internal static class AppPaths
{
    public static readonly string RootDirectory = Path.Combine(DocumentsDirectory(), "VRCNeph");
    public static readonly string GroupsDirectory = Path.Combine(RootDirectory, "Groups");
    public static readonly string ExportDirectory = Path.Combine(RootDirectory, "Export");
    public static readonly string BackupsDirectory = Path.Combine(RootDirectory, "Backups");
    public static readonly string AccountBackupsDirectory = Path.Combine(RootDirectory, "Account Avatars Backups");
    public static readonly string BackgroundDirectory = Path.Combine(RootDirectory, "Custom Background");
    public static readonly string GroupBackgroundDirectory = Path.Combine(BackgroundDirectory, "Groups");
    public static readonly string AvatarImageDirectory = Path.Combine(RootDirectory, "Avatar Images");
    public static readonly string DatabaseDirectory = Path.Combine(RootDirectory, "Database");
    public static readonly string ActivityDirectory = Path.Combine(RootDirectory, "Activity");
    public static readonly string LogsDirectory = Path.Combine(RootDirectory, "Logs");
    public static readonly string AppStatePath = Path.Combine(ActivityDirectory, "app-state.json");
    public static readonly string InternalStatePath = Path.Combine(ActivityDirectory, "backend-state.json");
    public static readonly string MessageHistoryPath = Path.Combine(RootDirectory, "messages.json");
    public static readonly string SettingsPath = Path.Combine(RootDirectory, "settings.json");
    public static readonly string AvatarKeyPath = Path.Combine(RootDirectory, "avatar-key.txt");
    public static readonly string UpdateFailureStatusPath = Path.Combine(RootDirectory, "update-failure.txt");
    public static readonly string OverlayHostStatePath = Path.Combine(RootDirectory, "overlay-host-state.json");
    public static readonly string OverlaySettingsPreviewPath = Path.Combine(RootDirectory, "overlay-settings-preview.json");
    public static readonly string SessionPath = Path.Combine(GroupsDirectory, "vrchat-session.json");

    private static bool _initialized;

    static AppPaths() => EnsureInitialized();

    public static void EnsureInitialized()
    {
        if (_initialized) return;
        _initialized = true;

        Directory.CreateDirectory(RootDirectory);
        NormalizeFolderName("Groups");
        NormalizeFolderName("Export");
        NormalizeFolderName("Backups");
        NormalizeFolderName("Account Avatars Backups");
        NormalizeFolderName("Custom Background");
        NormalizeFolderName("Database");
        NormalizeFolderName("Logs");
        Directory.CreateDirectory(GroupsDirectory);
        Directory.CreateDirectory(ExportDirectory);
        Directory.CreateDirectory(BackupsDirectory);
        Directory.CreateDirectory(AccountBackupsDirectory);
        Directory.CreateDirectory(BackgroundDirectory);
        Directory.CreateDirectory(GroupBackgroundDirectory);
        Directory.CreateDirectory(DatabaseDirectory);
        Directory.CreateDirectory(ActivityDirectory);
        Directory.CreateDirectory(LogsDirectory);
        EnsureJsonFile(MessageHistoryPath, "[]");
    }

    private static string DocumentsDirectory()
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!string.IsNullOrWhiteSpace(documents)) return documents;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents");
    }

    private static void EnsureJsonFile(string path, string contents)
    {
        if (File.Exists(path)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
    }

    private static void NormalizeFolderName(string desiredName)
    {
        var existingPath = Directory.EnumerateDirectories(RootDirectory)
            .FirstOrDefault(path => string.Equals(Path.GetFileName(path), desiredName, StringComparison.OrdinalIgnoreCase));
        if (existingPath is null) return;
        if (string.Equals(Path.GetFileName(existingPath), desiredName, StringComparison.Ordinal)) return;

        var desiredPath = Path.Combine(RootDirectory, desiredName);
        var tempPath = Path.Combine(RootDirectory, $".rename-{Guid.NewGuid():N}");
        Directory.Move(existingPath, tempPath);
        Directory.Move(tempPath, desiredPath);
    }
}

internal static class Program
{
    private const string AppUserModelId = "VRCNeph.Desktop";
    private const string UpdateRepositoryOwner = "TNephilim";
    private const string UpdateRepositoryName = "VRCNeph";
    private const string OverlayDisplayHotkey = "F8";
    private const string OverlayBridgePipeName = "VRCNeph.MainOverlayBridge";
    private const string LaunchHandoffMutexName = "Local\\VRCNeph.LaunchHandoff";
    private static Mutex? LaunchHandoffMutex;
    private static bool LaunchHandoffMutexHeld;
    private static readonly AvatarStore Store = new();
    private static readonly AppSettingsStore Settings = new();
    private static readonly MessageHistoryStore MessageHistory = new();
    private static readonly VrChatClient VrChat = new();
    private static readonly BackgroundStore Background = new();
    private static readonly AvatarDatabaseClient AvatarDatabase = new();
    private static readonly AppUpdateClient Updater = new(UpdateRepositoryOwner, UpdateRepositoryName);
    private static readonly AppLogStore Logs = new();
    private static readonly AppDataStore AppData = AppDataStore.Shared;
    private static readonly AppStateStore AppState = AppStateStore.Shared;
    private static readonly object SyncedOrderProgressGate = new();
    private static SyncedAvatarOrderProgress SyncedOrderProgress = new("", "idle", "", 0, 0);
    private static VrChatPipelineClient? Pipeline;
    private static VrChatLiveLogWatcher? LiveLogWatcher;
    private static PhotinoWindow? AppWindow;
    private static string OverlayAppPath = "";
    private static readonly object OverlayGate = new();
    private static readonly object OverlayBoundsSaveGate = new();
    private static System.Threading.Timer? OverlayBoundsSaveTimer;
    private static (int x, int y, int width, int height)? PendingOverlayBounds;
    private static readonly object AppEventGate = new();
    private static readonly Queue<string> PendingAppEvents = new();
    private static Process? OverlayProcess;
    private static OverlayHotkeyPoller? OverlayHotkey;
    private static VrChatHotkeyInputBlocker? RandomHotkeyInputBlocker;
    private static PhotinoWindow? OverlayWindow;
    private static nint OverlayWindowHandle;
    private static readonly object OverlayWindowManipulationGate = new();
    private static string OverlayAppliedHostMode = "";
    private static FileSystemWatcher? OverlayHostStateWatcher;
    private static System.Threading.Timer? OverlayHostStateTimer;
    private static FileSystemWatcher? OverlaySettingsPreviewWatcher;
    private static System.Threading.Timer? OverlaySettingsPreviewTimer;
    private static readonly object OverlaySettingsPreviewGate = new();
    private static AppSettings? PendingOverlaySettingsPreview;
    private static FileSystemWatcher? LibraryWatcher;
    private static System.Threading.Timer? LibraryChangeTimer;
    private static System.Threading.Timer? LocalAvatarCacheTimer;
    private static readonly object LibraryChangeGate = new();
    private static volatile bool MainWindowClosing;
    private static volatile bool MainWebReady;
    private static volatile bool OverlayWindowClosing;
    private static volatile bool OverlayWebReady;
    private static volatile bool OverlayNativeSizing;
    private static bool OverlayWindowSubclassInstalled;
    private static readonly OverlaySubclassProc OverlayWindowSubclassCallback = OverlayWindowSubclass;
    private static Mutex? OverlayHelperMutex;
    private static string OverlayAppliedHostToken = "";
    private static bool OverlayAppliedPanelVisible;
    private static OverlayLayout OverlayLayoutSnapshot = OverlayLayout.Empty;
    private static volatile bool SyncedOrderCloseBlocked;
    private static bool OverlayProcessMode;
    private static CancellationTokenSource? OverlayBridgeCts;
    private static Task? OverlayBridgeTask;
    private static readonly ConcurrentDictionary<string, TaskCompletionSource<ApiResponse>> OverlayBridgePending = new(StringComparer.Ordinal);

    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Any(arg => arg.Equals("--apply-update", StringComparison.OrdinalIgnoreCase)))
        {
            RunUpdateHelper(args);
            return;
        }

        if (args.Any(arg => arg.Equals("--overlay", StringComparison.OrdinalIgnoreCase)))
        {
            OverlayProcessMode = true;
            TrySetOverlayAppUserModelId();
            ConfigureWebViewUserDataFolder("overlay");
            RunOverlayProcess();
            return;
        }

        CloseEarlierInstancesForNewLaunch();
        TrySetAppUserModelId();
        ConfigureWebViewUserDataFolder("main");
        if (!VrChat.HasSavedSession)
        {
            Store.ResetSyncedGroupsToDefaults();
        }
        AppDataStore.Shared.Initialize();

        var appPath = Path.Combine(AppContext.BaseDirectory, "src", "App", "index.html");
        if (!File.Exists(appPath)) throw new FileNotFoundException("VRCNeph's installed UI files are missing.", appPath);
        OverlayAppPath = Path.Combine(Path.GetDirectoryName(appPath)!, "overlay.html");

        PhotinoWindow? window = null;
        window = new PhotinoWindow
        {
            Title = "VRCNeph",
            UseOsDefaultSize = false,
            Size = new Size(1500, 920),
            Centered = true,
            Resizable = true,
            Maximized = true
        }
        .RegisterWindowCreatedHandler((sender, _) =>
        {
            if (sender is not PhotinoWindow photino || !OperatingSystem.IsWindows()) return;
            try
            {
                var handle = photino.WindowHandle;
                if (handle == IntPtr.Zero) return;
                // This is the normal app window, not the overlay. A launch from the
                // desktop should surface VRCNeph instead of leaving it behind windows.
                ShowWindowAsync(handle, SwShow);
                SetForegroundWindow(handle);
            }
            catch { }
        })
        .RegisterWebMessageReceivedHandler((sender, message) =>
        {
            if (sender is not PhotinoWindow photino)
            {
                return;
            }

            MainWebReady = true;
            FlushPendingAppEvents();
            _ = Task.Run(async () =>
            {
                var response = await HandleMessageAsync(message);
                if (!MainWindowClosing)
                {
                    TrySendWebMessage(photino, JsonSerializer.Serialize(response, ProgramJson.Options));
                }
            });
        })
        .RegisterWindowClosingHandler((sender, _) =>
        {
            var syncedOrderProgress = GetSyncedOrderProgress();
            var syncedOrderApplying = SyncedOrderCloseBlocked || IsSyncedOrderApplying(syncedOrderProgress);
            if (syncedOrderApplying)
            {
                return true;
            }

            // Do not send a WebMessage from this callback: Photino may have already
            // released its native browser, which causes an access-violation crash.
            MainWindowClosing = true;
            MainWebReady = false;
            return false;
        })
        .Load(appPath);
        AppWindow = window;
        ReleaseLaunchHandoffMutex();
        StartOverlayBridgeServer();
        StartLibraryChangeWatcher();
        Pipeline = new VrChatPipelineClient(VrChat, async evt =>
        {
            try
            {
                Logs.Info("Pipeline", $"Live event received: {evt.Type}");
                var eventMessage = JsonSerializer.Serialize(AppEvent.Push("vrchatPipeline", evt), ProgramJson.Options);
                TrySendWebMessage(window, eventMessage);
                SendOverlayEvent("vrchatPipeline", evt);
                await Task.CompletedTask;
            }
            catch
            {
            }
        }, async status =>
        {
            try
            {
                if (status.Connected) Logs.Info("Pipeline", "Live sync connected.");
                else if (status.State.Equals("Connecting", StringComparison.OrdinalIgnoreCase)) Logs.Info("Pipeline", status.State);
                else if (!status.State.Equals("Stopped", StringComparison.OrdinalIgnoreCase)) Logs.Warn("Pipeline", status.State);
                var statusMessage = JsonSerializer.Serialize(AppEvent.Push("vrchatPipelineStatus", status), ProgramJson.Options);
                TrySendWebMessage(window, statusMessage);
                SendOverlayEvent("vrchatPipelineStatus", status);
                await Task.CompletedTask;
            }
            catch
            {
            }
        });

        ConfigureHotkeys();
        OverlayHostStateStore.Write(OverlayHostState.Hidden);
        if (Settings.Get().OverlayEnabled)
        {
            // Keep the helper alive for F8 and equip notices. Its native host
            // remains hidden until the requested surface is ready.
            _ = Task.Run(EnsureOverlayHost);
        }
        StartLocalAvatarCache();
        LiveLogWatcher = new VrChatLiveLogWatcher(evt =>
        {
            try
            {
                TrySendWebMessage(window, JsonSerializer.Serialize(AppEvent.Push("vrchatLogEvent", evt), ProgramJson.Options));
            }
            catch
            {
            }
        });
        LiveLogWatcher.Start();

        try
        {
            window.WaitForClose();
        }
        finally
        {
            OverlayHotkey?.Dispose();
            RandomHotkeyInputBlocker?.Dispose();
            StopLibraryChangeWatcher();
            LocalAvatarCacheTimer?.Dispose();
            LocalAvatarCacheTimer = null;
            LiveLogWatcher?.Dispose();
            LiveLogWatcher = null;
            CloseOverlay();
            StopOverlayBridgeServer();
            Pipeline.Stop();
        }
        Environment.Exit(0);
    }

    private static void RunOverlayProcess()
    {
        try
        {
            OverlayHelperMutex = new Mutex(true, "Local\\VRCNeph.Overlay.Helper", out var createdNew);
            if (!createdNew)
            {
                Logs.Info("App", "Overlay helper already exists; this helper will exit.");
                return;
            }
            OverlayWindowClosing = false;
            OverlayWebReady = false;
            OverlayAppliedHostMode = "";
            OverlayAppliedHostToken = "";
            OverlayAppliedPanelVisible = false;
            OverlayLayoutSnapshot = OverlayLayout.Empty;
            Logs.Info("App", "Overlay helper starting.");
            var overlaySettings = Settings.Get();
            var overlayPath = Path.Combine(AppContext.BaseDirectory, "src", "App", "overlay.html");
            if (!File.Exists(overlayPath)) throw new FileNotFoundException("VRCNeph's installed overlay files are missing.", overlayPath);

            var overlay = new PhotinoWindow
            {
                Title = "VRCNeph Overlay",
                UseOsDefaultSize = false,
                UseOsDefaultLocation = false,
                // Use the real overlay surface from the beginning.  Photino's
                // transparent WebView needs a normal composition surface; the
                // native host is hidden until the page is ready, so there is no
                // reason to create a separate bootstrap surface.
                Size = new Size(OverlayFixedWidth, Math.Clamp(overlaySettings.OverlayHeight, OverlayMinHeight, OverlayMaxHeight)),
                Location = new Point(0, 0),
                Resizable = true,
                Chromeless = true,
                // Photino's transparent host is required for the borderless
                // WebView surface to render as a non-activating in-game overlay.
                Transparent = true,
                Topmost = true,
                ContextMenuEnabled = false
            }
            .RegisterWindowCreatedHandler((sender, _) =>
            {
                if (sender is PhotinoWindow photino)
                {
                    OverlayWindow = photino;
                    OverlayWindowHandle = photino.WindowHandle;
                    ApplyOverlayWindowStyle(photino);
                }
                Logs.Info("App", "Overlay helper window created.");
            })
             .RegisterWebMessageReceivedHandler((sender, message) =>
             {
                 if (sender is not PhotinoWindow photino) return;
                 var wasReady = OverlayWebReady;
                 OverlayWebReady = true;
                 // Photino creates WebView2 after the native host is shown. Do
                 // not hide or resize that host until this first page message;
                 // doing so is what produced the blank black surface.
                 if (!wasReady) ApplyOverlayHostState(OverlayHostStateStore.Read(), force: true);
                 SendPendingOverlaySettingsPreview();
                ApiRequest? request = null;
                try { request = JsonSerializer.Deserialize<ApiRequest>(message, ProgramJson.Options); }
                catch { }
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var response = await HandleMessageAsync(message);
                        if (OverlayWindowClosing || !OverlayWebReady) return;
                        var responseMessage = JsonSerializer.Serialize(response, ProgramJson.Options);
                        // Photino's WebView bridge must be called on the
                        // window's UI thread. Requests arrive on the WebView
                        // thread, while host-state updates arrive from the
                        // file watcher; invoking here keeps both paths
                        // reliable instead of silently dropping the message.
                        photino.Invoke(() =>
                        {
                            if (!OverlayWindowClosing && OverlayWebReady) photino.SendWebMessage(responseMessage);
                        });
                    }
                    catch
                    {
                    }
                });
            })
            .RegisterWindowClosingHandler((_, _) =>
            {
                OverlayWindowClosing = true;
                OverlayWebReady = false;
                StopOverlayHostStateWatcher();
                StopOverlaySettingsPreviewWatcher();
                StopLibraryChangeWatcher();
                OverlayWindowHandle = IntPtr.Zero;
                OverlayWindow = null;
                OverlayHelperMutex?.Dispose();
                OverlayHelperMutex = null;
                return false;
            })
            .Load(overlayPath);

            StartLibraryChangeWatcher();
            StartOverlayHostStateWatcher();
            StartOverlaySettingsPreviewWatcher();
            overlay.WaitForClose();
            StopOverlayHostStateWatcher();
            StopOverlaySettingsPreviewWatcher();
            StopLibraryChangeWatcher();
            Logs.Info("App", "Overlay helper exiting.");
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            Logs.Error("App", "Overlay helper crashed.", ex.ToString());
            Environment.Exit(1);
        }
    }

    private static void ConfigureHotkeys()
    {
        OverlayHotkey?.Dispose();
        OverlayHotkey = null;
        RandomHotkeyInputBlocker?.Dispose();
        RandomHotkeyInputBlocker = null;
        var settings = Settings.Get();
        if (settings.OverlayEnabled)
        {
            OverlayHotkey = new OverlayHotkeyPoller(settings.OverlayHotkey, () =>
            {
                try
                {
                    Logs.Info("App", "Overlay hotkey detected.");
                    ToggleOverlay();
                }
                catch (Exception ex)
                {
                    Logs.Error("App", "Overlay hotkey failed.", ex.ToString());
                }
            }, registerGlobally: false);
            OverlayHotkey.Start();
            Logs.Info("App", $"Overlay hotkey ready ({(OverlayHotkey.UsingGlobalRegistration ? "system registration" : "key-state fallback")}).");
        }
        RandomHotkeyInputBlocker = new VrChatHotkeyInputBlocker(
            new (string Hotkey, Action Callback)[]
            {
                (settings.DatabaseRandomHotkey, (Action)(() =>
                {
                    try
                    {
                        Logs.Info("App", "Random database avatar hotkey detected.");
                        SendAppEvent("randomDatabaseAvatarHotkey", new { });
                    }
                    catch (Exception ex)
                    {
                        Logs.Error("App", "Random database avatar hotkey failed.", ex.ToString());
                    }
                })),
                (settings.FavoriteRandomHotkey, (Action)(() =>
                {
                    try
                    {
                        Logs.Info("App", "Random favorite avatar hotkey detected.");
                        SendAppEvent("randomFavoriteAvatarHotkey", new { });
                    }
                    catch (Exception ex)
                    {
                        Logs.Error("App", "Random favorite avatar hotkey failed.", ex.ToString());
                    }
                }))
            },
            IsVrChatForeground);
        RandomHotkeyInputBlocker.Start();
    }

    private static void StartLocalAvatarCache()
    {
        LocalAvatarCacheTimer?.Dispose();
        LocalAvatarCacheTimer = new System.Threading.Timer(_ => _ = Task.Run(() => AvatarDatabase.RefreshLocalEncounterCache()), null, TimeSpan.Zero, TimeSpan.FromMinutes(2));
    }

    private static object SaveSettings(AppSettings settings)
    {
        var saved = Settings.Save(settings);
        ConfigureHotkeys();
        if (saved.OverlayEnabled)
        {
            _ = Task.Run(EnsureOverlayHost);
        }
        else
        {
            OverlayHostStateStore.Write(OverlayHostState.Hidden);
            CloseOverlay();
        }
        return saved;
    }

    private static void TrySetAppUserModelId()
    {
        if (!OperatingSystem.IsWindows()) return;
        try { SetCurrentProcessExplicitAppUserModelID(AppUserModelId); }
        catch { }
    }

    private static void TrySetOverlayAppUserModelId()
    {
        if (!OperatingSystem.IsWindows()) return;
        try { SetCurrentProcessExplicitAppUserModelID($"{AppUserModelId}.Overlay"); }
        catch { }
    }

    private static void ConfigureWebViewUserDataFolder(string surface)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var profilePath = Path.Combine(localAppData, "VRCNeph", "WebView2", surface);
        Directory.CreateDirectory(profilePath);
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", profilePath, EnvironmentVariableTarget.Process);
    }

    private static void SendAppEvent(string name, object data)
    {
        if (MainWindowClosing) return;
        var message = JsonSerializer.Serialize(AppEvent.Push(name, data), ProgramJson.Options);
        if (!MainWebReady || AppWindow is null)
        {
            lock (AppEventGate)
            {
                if (PendingAppEvents.Count >= 32) PendingAppEvents.Dequeue();
                PendingAppEvents.Enqueue(message);
            }
            return;
        }
        TrySendWebMessage(AppWindow, message);
    }

    private static void FlushPendingAppEvents()
    {
        string[] pending;
        lock (AppEventGate)
        {
            if (PendingAppEvents.Count == 0) return;
            pending = PendingAppEvents.ToArray();
            PendingAppEvents.Clear();
        }
        foreach (var message in pending) TrySendWebMessage(AppWindow, message);
    }

    private static void SendOverlayEvent(string name, object data)
    {
        if (OverlayWindowClosing) return;
        try
        {
            var message = JsonSerializer.Serialize(AppEvent.Push(name, data), ProgramJson.Options);
            var window = OverlayWindow;
            if (OverlayWebReady && window is not null)
            {
                window.Invoke(() =>
                {
                    if (!OverlayWindowClosing && OverlayWebReady) window.SendWebMessage(message);
                });
            }
        }
        catch
        {
        }
    }

    private static void StartOverlayBridgeServer()
    {
        if (OverlayBridgeTask is not null) return;
        OverlayBridgeCts = new CancellationTokenSource();
        OverlayBridgeTask = Task.Run(() => RunOverlayBridgeServerAsync(OverlayBridgeCts.Token));
    }

    private static void StopOverlayBridgeServer()
    {
        var cts = OverlayBridgeCts;
        OverlayBridgeCts = null;
        if (cts is null) return;
        try { cts.Cancel(); } catch { }
        foreach (var pending in OverlayBridgePending.Values) pending.TrySetResult(ApiResponse.Failure(null, "The main app is closing."));
        OverlayBridgePending.Clear();
        try { OverlayBridgeTask?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        OverlayBridgeTask = null;
        cts.Dispose();
    }

    private static async Task RunOverlayBridgeServerAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    OverlayBridgePipeName,
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(cancellationToken);
                using var reader = new StreamReader(server, Encoding.UTF8, false, 4096, leaveOpen: true);
                await using var writer = new StreamWriter(server, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
                var line = await reader.ReadLineAsync(cancellationToken);
                if (string.IsNullOrWhiteSpace(line)) continue;
                var request = JsonSerializer.Deserialize<OverlayBridgePipeRequest>(line, ProgramJson.Options);
                if (request is null || string.IsNullOrWhiteSpace(request.Id) || string.IsNullOrWhiteSpace(request.Command))
                {
                    await writer.WriteLineAsync(JsonSerializer.Serialize(ApiResponse.Failure(null, "Invalid overlay bridge request."), ProgramJson.Options));
                    continue;
                }

                var completion = new TaskCompletionSource<ApiResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!OverlayBridgePending.TryAdd(request.Id, completion))
                {
                    await writer.WriteLineAsync(JsonSerializer.Serialize(ApiResponse.Failure(request.Id, "Duplicate overlay bridge request."), ProgramJson.Options));
                    continue;
                }

                SendAppEvent("overlayBridgeRequest", new { requestId = request.Id, command = request.Command, payload = request.Payload });
                ApiResponse response;
                try
                {
                    response = await completion.Task.WaitAsync(TimeSpan.FromMinutes(10), cancellationToken);
                }
                catch (TimeoutException)
                {
                    response = ApiResponse.Failure(request.Id, "The main app did not finish the overlay action in time.");
                }
                finally
                {
                    OverlayBridgePending.TryRemove(request.Id, out _);
                }
                await writer.WriteLineAsync(JsonSerializer.Serialize(response, ProgramJson.Options));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Logs.Warn("App", "Overlay bridge request failed.", ex.Message);
            }
        }
    }

    private static async Task<object?> SendOverlayBridgeRequestAsync(ApiRequest request)
    {
        if (!OverlayProcessMode) throw new InvalidOperationException("Overlay bridge requests are only available from the overlay helper.");
        await using var client = new NamedPipeClientStream(".", OverlayBridgePipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(5000);
        using var reader = new StreamReader(client, Encoding.UTF8, false, 4096, leaveOpen: true);
        await using var writer = new StreamWriter(client, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
        var bridgeRequest = new OverlayBridgePipeRequest(Guid.NewGuid().ToString("N"), request.Command, request.Payload);
        await writer.WriteLineAsync(JsonSerializer.Serialize(bridgeRequest, ProgramJson.Options));
        var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(10));
        var response = JsonSerializer.Deserialize<ApiResponse>(line ?? "", ProgramJson.Options)
            ?? ApiResponse.Failure(bridgeRequest.Id, "The main app returned an invalid overlay response.");
        if (!response.Ok) throw new InvalidOperationException(response.Error ?? "The main app rejected the overlay action.");
        return response.Data;
    }

    private static object CompleteOverlayBridgeResponse(OverlayBridgeResponseInput input)
    {
        if (string.IsNullOrWhiteSpace(input.RequestId)) throw new InvalidOperationException("Overlay bridge response is missing its request ID.");
        var response = input.Ok
            ? ApiResponse.Success(input.RequestId, input.Data)
            : ApiResponse.Failure(input.RequestId, input.Error ?? "The overlay action failed.");
        if (!OverlayBridgePending.TryGetValue(input.RequestId, out var completion)) throw new InvalidOperationException("Overlay bridge request is no longer pending.");
        completion.TrySetResult(response);
        return new { accepted = true };
    }

    private static void TrySendWebMessage(PhotinoWindow? window, string message)
    {
        if (window is null || MainWindowClosing || !MainWebReady) return;
        try { window.SendWebMessage(message); }
        catch { }
    }

    private static void StartLibraryChangeWatcher()
    {
        lock (LibraryChangeGate)
        {
            if (LibraryWatcher is not null) return;
            Directory.CreateDirectory(AppPaths.GroupsDirectory);
            LibraryChangeTimer = new System.Threading.Timer(_ => _ = Task.Run(async () => await PushLibraryChangedAsync()), null, System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
            LibraryWatcher = new FileSystemWatcher(AppPaths.GroupsDirectory, "library.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime | NotifyFilters.FileName
            };
            FileSystemEventHandler changed = (_, _) => ScheduleLibraryChangedPush();
            RenamedEventHandler renamed = (_, _) => ScheduleLibraryChangedPush();
            LibraryWatcher.Changed += changed;
            LibraryWatcher.Created += changed;
            LibraryWatcher.Renamed += renamed;
            LibraryWatcher.EnableRaisingEvents = true;
        }
    }

    private static void StopLibraryChangeWatcher()
    {
        lock (LibraryChangeGate)
        {
            LibraryWatcher?.Dispose();
            LibraryWatcher = null;
            LibraryChangeTimer?.Dispose();
            LibraryChangeTimer = null;
        }
    }

    private static void ScheduleLibraryChangedPush()
    {
        lock (LibraryChangeGate)
        {
            LibraryChangeTimer?.Change(180, System.Threading.Timeout.Infinite);
        }
    }

    private static async Task PushLibraryChangedAsync()
    {
        try
        {
            await NotifyLibraryChangedAsync(Store.GetLibrary());
        }
        catch (Exception ex)
        {
            Logs.Warn("App", "Library refresh event failed.", ex.Message);
        }
    }

    private static async Task NotifyLibraryChangedAsync(LibraryData library)
    {
        SendAppEvent("libraryChanged", library);
        if (OverlayWindow is not null)
        {
            SendOverlayEvent("overlayRefresh", await BuildOverlaySnapshotAsync());
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appID);

    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExTransparent = 0x00000020;
    private const int WsExLayered = 0x00080000;
    private const int WsExNoActivate = 0x08000000;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpShowWindow = 0x0040;
    private const int SwShow = 5;
    private const int SwShowNoActivate = 4;
    private const int SwHide = 0;
    private const int WmNcLButtonDown = 0x00A1;
    private const int WmNcDestroy = 0x0082;
    private const int WmSizing = 0x0214;
    private const int WmszTop = 3;
    private const int WmszBottom = 6;
    private const int HtTop = 12;
    private const int HtBottom = 15;
    private const int OverlayFixedWidth = 360;
    private const int OverlayMinHeight = 420;
    private const int OverlayMaxHeight = 800;
    private static readonly nint HwndTopmost = new(-1);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern nint GetWindowLongPtr(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessage(nint hWnd, int msg, nint wParam, nint lParam);

    private delegate nint OverlaySubclassProc(nint hWnd, uint message, nint wParam, nint lParam, nuint subclassId, nuint referenceData);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(nint hWnd, OverlaySubclassProc callback, nuint subclassId, nuint referenceData);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(nint hWnd, OverlaySubclassProc callback, nuint subclassId);

    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint hWnd, uint message, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ShowWindowAsync(nint hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(nint hWnd, out WindowRect rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private static bool IsVrChatForeground()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var foregroundWindow = GetForegroundWindow();
            if (foregroundWindow == IntPtr.Zero) return false;
            GetWindowThreadProcessId(foregroundWindow, out var processId);
            if (processId == 0) return false;
            using var process = Process.GetProcessById((int)processId);
            return process.ProcessName.Equals("VRChat", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static Rectangle GetOverlayDisplayBounds()
    {
        var fallback = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
        try
        {
            // With no game open, the overlay belongs on the monitor containing
            // the main VRCNeph window rather than being forced to the primary
            // display.
            if (AppWindow is not null && AppWindow.WindowHandle != IntPtr.Zero)
            {
                var appScreen = System.Windows.Forms.Screen.FromHandle(AppWindow.WindowHandle);
                if (appScreen is not null) fallback = appScreen.Bounds;
            }
        }
        catch { }
        if (!OperatingSystem.IsWindows()) return fallback;

        try
        {
            // Prefer the foreground window when VRChat is focused. This handles
            // borderless/fullscreen game windows and is the most direct signal
            // for the monitor where the user is currently playing.
            var foregroundWindow = GetForegroundWindow();
            if (foregroundWindow != IntPtr.Zero)
            {
                GetWindowThreadProcessId(foregroundWindow, out var foregroundProcessId);
                if (foregroundProcessId != 0)
                {
                    using var foregroundProcess = Process.GetProcessById((int)foregroundProcessId);
                    if (foregroundProcess.ProcessName.Equals("VRChat", StringComparison.OrdinalIgnoreCase))
                    {
                        var foregroundScreen = System.Windows.Forms.Screen.FromHandle(foregroundWindow);
                        if (foregroundScreen is not null) return foregroundScreen.Bounds;
                    }
                }
            }

            // If VRCNeph is foreground while VRChat is still running, use
            // VRChat's own top-level window instead of the overlay helper.
            foreach (var process in Process.GetProcessesByName("VRChat"))
            {
                try
                {
                    process.Refresh();
                    var gameWindow = process.MainWindowHandle;
                    if (gameWindow == IntPtr.Zero) continue;
                    var gameScreen = System.Windows.Forms.Screen.FromHandle(gameWindow);
                    if (gameScreen is not null) return gameScreen.Bounds;
                }
                finally
                {
                    process.Dispose();
                }
            }

            // The overlay runs in a separate helper process, so its own
            // AppWindow handle is not the user's VRCNeph window. Resolve the
            // monitor from the visible main app window before falling back to
            // the primary display. This keeps F8 usable when VRChat is closed
            // and VRCNeph is on a secondary monitor.
            foreach (var process in Process.GetProcessesByName("VRCNeph.App"))
            {
                try
                {
                    if (process.Id == Environment.ProcessId) continue;
                    process.Refresh();
                    if (!process.MainWindowTitle.Equals("VRCNeph", StringComparison.OrdinalIgnoreCase)) continue;
                    var appWindow = process.MainWindowHandle;
                    if (appWindow == IntPtr.Zero) continue;
                    var appScreen = System.Windows.Forms.Screen.FromHandle(appWindow);
                    if (appScreen is not null) return appScreen.Bounds;
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
        catch
        {
            // Monitor lookup is best-effort; the primary display is a safe
            // fallback if VRChat is closing or its window is unavailable.
        }

        return fallback;
    }

    private static void UpdateSyncedOrderProgress(SyncedAvatarOrderProgress progress)
    {
        lock (SyncedOrderProgressGate) SyncedOrderProgress = progress;
    }

    private static SyncedAvatarOrderProgress GetSyncedOrderProgress()
    {
        lock (SyncedOrderProgressGate) return SyncedOrderProgress;
    }

    private static bool IsSyncedOrderApplying(SyncedAvatarOrderProgress progress)
    {
        return !string.IsNullOrWhiteSpace(progress.GroupId)
            && !progress.Stage.Equals("idle", StringComparison.OrdinalIgnoreCase)
            && !progress.Stage.Equals("complete", StringComparison.OrdinalIgnoreCase)
            && !progress.Stage.Equals("failed", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<ChatMessageResult> SendMainAppChatMessageAsync(ApiRequest request)
    {
        if (OverlayProcessMode) throw new InvalidOperationException("Chat messaging is available in the main app only.");
        return await VrChat.SendChatMessageAsync(GetPayload<ChatMessageInput>(request));
    }

    private static async Task<ApiResponse> HandleMessageAsync(string message)
    {
        ApiRequest? request = null;
        try
        {
            request = JsonSerializer.Deserialize<ApiRequest>(message, ProgramJson.Options);
            if (request is null) return ApiResponse.Failure(null, "Invalid request.");
            var result = request.Command switch
            {
                "list" => Store.GetLibrary(),
                "logsList" => Logs.List(),
                "logsClear" => Logs.Clear(),
                "logsFolder" => new { path = AppPaths.LogsDirectory },
                "appStateLoad" => AppState.Load(),
                "appStateLoadFresh" => AppState.Reload(),
                "appStateSave" => AppState.Save(GetPayload<AppStateSaveInput>(request)),
                "appStateRemove" => AppState.Remove(GetPayload<IdInput>(request).Id),
                "syncHealth" => AppData.GetSyncHealth(),
                "syncActionsList" => AppData.ListSyncActions(),
                "syncConflictsList" => AppData.ListSyncConflicts(),
                "syncActionRecord" => AppData.RecordSyncAction(GetPayload<SyncActionRecordInput>(request)),
                "syncActionDismiss" => AppData.DismissSyncAction(GetPayload<IdInput>(request).Id),
                "syncConflictResolve" => AppData.ResolveSyncConflict(GetPayload<IdInput>(request).Id),
                "syncConflictsResolve" => AppData.ResolveSyncConflicts(GetPayload<IdsInput>(request).Ids),
                "metadataHistoryList" => AppData.ListMetadataHistory(),
                "messageHistoryLoad" => MessageHistory.Load(),
                "messageHistorySave" => MessageHistory.Save(GetPayload<MessageHistorySaveInput>(request).Items),
                "messageHistoryClear" => MessageHistory.Clear(),
                "diagnosticsGet" => await Diagnostics.GetAsync(VrChat, AvatarDatabase, Updater),
                "createGroup" => Store.CreateGroup(GetPayload<GroupInput>(request)),
                "updateGroup" => Store.UpdateGroup(GetPayload<GroupInput>(request)),
                "deleteGroup" => Store.DeleteGroup(GetPayload<IdInput>(request).Id),
                "copyGroup" => Store.CopyGroup(GetPayload<IdInput>(request).Id),
                "copyGroupToExisting" => Store.CopyGroupToExisting(GetPayload<CopyGroupToExistingInput>(request)),
                "setGroupReorderLock" => Store.SetGroupReorderLock(GetPayload<GroupLockInput>(request)),
                "reorderGroup" => Store.ReorderGroup(GetPayload<ReorderInput>(request)),
                "saveAvatar" => Store.SaveAvatar(GetPayload<AvatarInput>(request)),
                "unfavoriteAvatar" => Store.UnfavoriteAvatar(GetPayload<IdInput>(request).Id),
                "deleteAvatar" => Store.UnfavoriteAvatar(GetPayload<IdInput>(request).Id, archive: false),
                "moveAvatar" => Store.MoveAvatar(GetPayload<MoveAvatarInput>(request)),
                "copyAvatar" => Store.CopyAvatar(GetPayload<MoveAvatarInput>(request)),
                "copyAvatars" => Store.CopyAvatars(GetPayload<CopyAvatarsInput>(request)),
                "avatarImageReplace" => Store.ReplaceAvatarImage(GetPayload<IdInput>(request).Id),
                "avatarImageRestore" => Store.RestoreAvatarImage(GetPayload<IdInput>(request).Id),
                "reorderAvatar" => Store.ReorderAvatar(GetPayload<ReorderInput>(request)),
                "reorderAvatars" => Store.ReorderAvatars(GetPayload<AvatarOrderInput>(request)),
                "backupGroup" => Store.BackupGroup(GetPayload<IdInput>(request).Id),
                "accountBackupCreate" => await Store.CreateAccountBackupAsync(VrChat, "manual"),
                "accountBackupList" => Store.ListAccountBackups(),
                "accountBackupFolder" => new { path = AppPaths.AccountBackupsDirectory },
                "applySyncedAvatarOrder" => await ApplySyncedAvatarOrderWithCloseBlock(GetPayload<SyncedAvatarOrderInput>(request)),
                "syncedAvatarOrderProgress" => GetSyncedOrderProgress(),
                "clearGroupAvatars" => await Store.ClearGroupAvatarsAsync(GetPayload<IdInput>(request).Id, VrChat),
                "importLibrary" => Store.Import(request.Payload),
                "exportLibrary" => Store.ExportToFile(),
                "exportGroup" => Store.ExportGroup(GetPayload<IdInput>(request).Id),
                "exportJson" => ExportJson(GetPayload<ExportJsonInput>(request)),
                "openFolder" => OpenFolder(GetPayload<IdInput>(request).Path),
                "openGame" => OpenGame(),
                "vrchatRunning" => new { running = VrChatLogWatcher.IsVrChatRunning() },
                "vrchatReady" => new { ready = VrChatLogWatcher.IsVrChatReady(GetPayload<VrChatReadinessInput>(request).LaunchedAt) },
                "overlayShow" => ShowOverlay(),
                "overlayHide" => HideOverlay(),
                "overlayToggle" => ToggleOverlay(),
                "overlaySnapshot" => await BuildOverlaySnapshotAsync(),
                "overlaySettingsPreview" => PreviewOverlaySettings(GetPayload<AppSettings>(request)),
                "overlayEquipNotice" => ShowEquipNotice(GetPayload<AvatarInput>(request)),
                "overlayHostState" => GetOverlayHostState(),
                "overlayMoveWindow" => MoveOverlayWindow(GetPayload<OverlayMoveInput>(request)),
                "overlayBeginNativeResize" => BeginNativeOverlayResize(GetPayload<OverlayResizeInput>(request)),
                "overlayResizeWindow" => ResizeOverlayWindow(GetPayload<OverlayResizeInput>(request)),
                "overlayBeginTextInput" => SetOverlayTextInputMode(true),
                "overlayEndTextInput" => SetOverlayTextInputMode(false),
                "overlayBridgeRequest" => await SendOverlayBridgeRequestAsync(request),
                "overlayBridgeResponse" => CompleteOverlayBridgeResponse(GetPayload<OverlayBridgeResponseInput>(request)),
                "pickGroupIcon" => PickGroupIcon(),
                "fetchAvatar" => await VrChat.FetchAvatarAsync(GetPayload<IdInput>(request).Id),
                "vrchatSession" => await VrChat.GetSessionAsync(),
                "vrchatLogin" => await VrChat.LoginAsync(GetPayload<LoginInput>(request)),
                "vrchatTwoFactor" => await VrChat.TwoFactorAsync(GetPayload<TwoFactorInput>(request)),
                "vrchatUpdateCurrentUser" => await VrChat.UpdateCurrentUserAsync(GetPayload<VrChatProfileUpdateInput>(request)),
                "vrchatLogout" => LogoutAndResetSyncedGroups(),
                "vrchatPipelineStart" => Pipeline is null ? VrChatPipelineStatus.Unavailable : await Pipeline.StartAsync(),
                "vrchatPipelineStop" => PipelineStop(),
                "vrchatPipelineStatus" => Pipeline?.Status() ?? VrChatPipelineStatus.Unavailable,
                "vrchatSyncFavorites" => await Store.SyncVrChatFavoritesAsync(VrChat),
                "vrchatSaveCurrentAvatar" => Store.SaveCurrentAvatar(await VrChat.CurrentAvatarAsync(), GetPayload<CurrentAvatarInput>(request).GroupId),
                "vrchatCurrentAvatar" => await VrChat.CurrentAvatarAsync(),
                "vrchatAvatarDetail" => await VrChat.FetchAvatarAsync(GetPayload<IdInput>(request).Id),
                "vrchatAvatarStyles" => await VrChat.GetAvatarStylesAsync(),
                "vrchatAvatarUpdate" => await VrChat.UpdateAvatarAsync(GetPayload<VrChatAvatarUpdateInput>(request)),
                "vrchatAvatarDelete" => await VrChat.DeleteAvatarAsync(GetPayload<IdInput>(request).Id),
                "vrchatAvatarImageUpdate" => await VrChat.UpdateAvatarImageAsync(GetPayload<VrChatAvatarImageInput>(request)),
                "vrchatAvatarLocalUpdate" => Store.ApplyUploadedAvatarUpdate(GetPayload<AvatarInput>(request)),
                "vrchatAvatarLocalDelete" => Store.RemoveUploadedAvatar(GetPayload<IdInput>(request).Id),
                "vrchatSelectAvatar" => await SelectAndLogAvatarAsync(GetPayload<IdInput>(request).Id),
                "vrchatLogAvatar" => Store.SaveRecentAvatar(await VrChat.FetchAvatarAsync(GetPayload<IdInput>(request).Id)),
                "vrchatLogCurrentAvatar" => Store.SaveRecentAvatar(await VrChat.CurrentAvatarAsync()),
                "vrchatFriendsList" => await VrChat.GetFriendsAsync(GetPayload<PageInput>(request)),
                "vrchatFriendDetail" => await VrChat.GetFriendAsync(GetPayload<IdInput>(request).Id),
                "vrchatFavoriteFriends" => await VrChat.GetFavoriteFriendsAsync(GetPayload<PageInput>(request)),
                "vrchatUserCurrentAvatar" => await VrChat.GetUserCurrentAvatarAsync(GetPayload<IdInput>(request).Id),
                "vrchatFriendGroups" => await VrChat.GetUserGroupsAsync(GetPayload<IdInput>(request).Id),
                "vrchatGroupDetail" => await VrChat.GetGroupDetailAsync(GetPayload<IdInput>(request).Id),
                "vrchatGroupMembers" => await VrChat.GetGroupMembersAsync(GetPayload<IdInput>(request).Id),
                "vrchatUserUploadedAvatars" => await VrChat.GetUserUploadedAvatarsAsync(GetPayload<IdInput>(request).Id),
                "vrchatUserWorlds" => await VrChat.GetUserWorldsAsync(GetPayload<IdInput>(request).Id),
                "vrchatMutualFriends" => await VrChat.GetMutualFriendsAsync(GetPayload<IdInput>(request).Id),
                "vrchatEncounterHistory" => VrChatLogWatcher.EncounterHistory(GetPayload<EncounterHistoryInput>(request)),
                "vrchatPlayerActivityLog" => VrChatLogWatcher.PlayerActivityLog(GetPayload<PlayerActivityLogInput>(request)),
                "vrchatAvatarEncounterLog" => VrChatLogWatcher.RecentAvatarEncounters(GetPayload<PlayerActivityLogInput>(request).Limit),
                "vrchatFriendRequest" => await VrChat.SendFriendRequestAsync(GetPayload<IdInput>(request).Id),
                "vrchatUnfriend" => await VrChat.UnfriendAsync(GetPayload<IdInput>(request).Id),
                "vrchatBlockUser" => await VrChat.ModerateUserAsync(GetPayload<UserModerationInput>(request).Id, "block"),
                "vrchatUnblockUser" => await VrChat.UnmoderateUserAsync(GetPayload<UserModerationInput>(request).Id, "block"),
                "vrchatInviteMessages" => await VrChat.GetInviteMessagesAsync(GetPayload<InviteMessageInput>(request).Type),
                "vrchatUpdateInviteMessage" => await VrChat.UpdateInviteMessageAsync(GetPayload<InviteMessageUpdateInput>(request)),
                "vrchatInviteUser" => await VrChat.InviteUserAsync(GetPayload<InviteUserInput>(request)),
                "vrchatRequestInvite" => await VrChat.RequestInviteAsync(GetPayload<RequestInviteInput>(request)),
                "mainSendChatMessage" => await SendMainAppChatMessageAsync(request),
                "vrchatNotifications" => await VrChat.GetNotificationsAsync(GetPayload<PageInput>(request)),
                "vrchatAcceptNotification" => await VrChat.AcceptNotificationAsync(GetPayload<IdInput>(request).Id),
                "vrchatAcceptFriendRequest" => await VrChat.AcceptNotificationAsync(GetPayload<IdInput>(request).Id),
                "vrchatDeclineNotification" => await VrChat.DeleteNotificationAsync(GetPayload<IdInput>(request).Id),
                "vrchatWorldSearch" => await VrChat.SearchWorldsAsync(GetPayload<WorldSearchInput>(request)),
                "vrchatFavoriteWorlds" => await VrChat.GetFavoriteWorldsAsync(GetPayload<PageInput>(request)),
                "vrchatFavoriteWorldGroups" => await VrChat.GetFavoriteWorldGroupsAsync(GetPayload<PageInput>(request)),
                "vrchatFavoriteFriendGroups" => await VrChat.GetFavoriteFriendGroupsAsync(GetPayload<PageInput>(request)),
                "vrchatFavoriteWorldAdd" => await VrChat.AddFavoriteWorldAsync(GetPayload<WorldFavoriteInput>(request)),
                "vrchatFavoriteWorldRemove" => await VrChat.RemoveFavoriteWorldAsync(GetPayload<IdInput>(request).Id),
                "vrchatWorldDetail" => await VrChat.GetWorldDetailAsync(GetPayload<IdInput>(request).Id),
                "vrchatWorldVisitHistory" => VrChatLogWatcher.WorldVisitHistory(GetPayload<WorldVisitHistoryInput>(request)),
                "vrchatRecentWorldLocations" => new { items = VrChatLogWatcher.RecentWorldLocations(GetPayload<PageInput>(request).Limit) },
                "vrchatLatestLogLocation" => VrChatLogWatcher.LatestWorldLocation(),
                "vrchatOpenWorld" => await VrChat.OpenWorldAsync(GetPayload<WorldLaunchInput>(request)),
                "vrchatCreateWorldInstance" => await VrChat.CreateWorldInstanceAsync(GetPayload<WorldInstanceCreateInput>(request)),
                "vrchatSetHomeWorld" => await VrChat.SetHomeWorldAsync(GetPayload<IdInput>(request).Id),
                "vrchatCurrentLocation" => await VrChat.GetCurrentLocationAsync(),
                "vrchatFavoriteAdd" => await VrChat.AddFavoriteAvatarAsync(GetPayload<VrChatFavoriteChangeInput>(request)),
                "vrchatFavoriteRemove" => await VrChat.RemoveFavoriteAvatarAsync(GetPayload<VrChatFavoriteChangeInput>(request)),
                "settingsGet" => Settings.Get(),
                "settingsSave" => SaveSettings(GetPayload<AppSettings>(request)),
                "backgroundGet" => Background.GetBackground(GetPayload<BackgroundInput>(request).GroupId, Store.GroupName(GetPayload<BackgroundInput>(request).GroupId)),
                "backgroundInfo" => Background.GetBackgroundInfo(GetPayload<BackgroundInput>(request).GroupId, Store.GroupName(GetPayload<BackgroundInput>(request).GroupId)),
                "backgroundFolder" => BackgroundFolder(GetPayload<BackgroundInput>(request)),
                "backgroundImport" => ImportBackgrounds(GetPayload<BackgroundInput>(request)),
                "backgroundClear" => ClearBackgrounds(GetPayload<BackgroundInput>(request)),
                "backupList" => ListBackups(),
                "backupRestore" => Store.RestoreBackup(GetPayload<BackupRestoreInput>(request)),
                "avatarDatabaseSearch" => await AvatarDatabase.SearchAsync(GetPayload<AvatarSearchInput>(request), VrChat),
                "avatarDatabaseCount" => await AvatarDatabase.CountAsync(GetPayload<AvatarSearchInput>(request)),
                "avatarDatabaseCountProgress" => AvatarDatabase.CountProgress(GetPayload<AvatarSearchInput>(request)),
                "avatarDatabaseRandom" => await AvatarDatabase.RandomAsync(GetPayload<AvatarSearchInput>(request), VrChat),
                "avatarDatabaseCancel" => AvatarDatabase.CancelDatabaseQueries(),
                "avatarDatabaseResolveImage" => await AvatarDatabase.ResolveByImageAsync(GetPayload<AvatarImageResolveInput>(request), VrChat),
                "avatarDatabaseSourceStatus" => await AvatarDatabase.GetSourceStatusAsync(),
                "avatarDatabasePasUpdateStatus" => await AvatarDatabase.GetPasUpdateStatusAsync(),
                "avatarDatabasePasUpdate" => await AvatarDatabase.UpdatePasDatabaseAsync(),
                "appVersion" => AppUpdateClient.CurrentVersionInfo(UpdateRepositoryOwner, UpdateRepositoryName),
                "updateCheck" => await Updater.CheckAsync(),
                "updateFailureStatus" => AppUpdateClient.ConsumeFailureStatus(),
                "updateInstall" => await Updater.InstallAsync(),
                "appCloseConfirmed" => CloseApp(),
                _ => throw new InvalidOperationException($"Unknown command '{request.Command}'.")
            };
            LogCommandSuccess(request.Command, result);
            if (TryGetChangedLibrary(result, out var changedLibrary))
            {
                await NotifyLibraryChangedAsync(changedLibrary);
            }
            return ApiResponse.Success(request.Id, result);
        }
        catch (Exception ex)
        {
            if (request is not null) LogCommandFailure(request.Command, ex);
            return ApiResponse.Failure(request?.Id, ex.Message);
        }
    }

    private static bool TryGetChangedLibrary(object? result, out LibraryData library)
    {
        switch (result)
        {
            case LibraryData direct:
                library = direct;
                return true;
            case VrChatSyncResult sync:
                library = sync.Library;
                return true;
            case SyncedAvatarOrderApplyResult syncedOrder:
                library = syncedOrder.Library;
                return true;
            case GroupClearResult clear:
                library = clear.Library;
                return true;
            default:
                library = new LibraryData();
                return false;
        }
    }

    private static void LogCommandSuccess(string command, object? result)
    {
        switch (command)
        {
            case "deleteGroup": Logs.Warn("Groups", "Group deleted."); break;
            case "unfavoriteAvatar": Logs.Warn("Avatars", "Avatar unfavorited."); break;
            case "deleteAvatar": Logs.Warn("Avatars", "Avatar removed."); break;
            case "clearGroupAvatars":
                if (result is GroupClearResult clear) Logs.Warn("Avatars", $"Cleared {clear.Removed} avatars from group.");
                else Logs.Warn("Avatars", "Cleared group avatars.");
                break;
            case "backupRestore": Logs.Warn("Backups", "Backup restored."); break;
            case "accountBackupCreate": Logs.Info("Backups", "Account backup created."); break;
            case "importLibrary": Logs.Info("Import", "Library import completed."); break;
            case "exportLibrary": Logs.Info("Export", "Library export completed."); break;
            case "exportGroup": Logs.Info("Export", "Group export completed."); break;
            case "exportJson": Logs.Info("Export", "JSON export completed."); break;
            case "vrchatLogin":
                Logs.Info("VRChat", result is VrChatSessionState session && session.RequiresTwoFactor ? "VRChat login requires two-factor verification." : "VRChat login completed.");
                break;
            case "vrchatTwoFactor": Logs.Info("VRChat", "VRChat two-factor verification completed."); break;
            case "vrchatLogout": Logs.Info("VRChat", "VRChat logout completed."); break;
            case "mainSendChatMessage": Logs.Info("VRChat", "Message sent through invite system."); break;
            case "vrchatNotifications": Logs.Info("VRChat", "Notifications refreshed."); break;
            case "vrchatAcceptNotification": Logs.Info("VRChat", "Notification accepted."); break;
            case "vrchatAcceptFriendRequest": Logs.Info("VRChat", "Friend request accepted."); break;
            case "vrchatDeclineNotification": Logs.Info("VRChat", "Notification declined."); break;
            case "vrchatSyncFavorites":
                if (result is VrChatSyncResult sync)
                {
                    AppData.RecordSyncResult(sync, true, "");
                    Logs.Info("VRChat", $"Favorites synced. Groups: {sync.GroupsSynced}. Avatars: {sync.AvatarsSynced}. Updated: {sync.UpdatedAvatars}. Uploaded: {sync.UploadedAvatars}. Moved to deleted: {sync.MovedToDeleted}.");
                }
                else Logs.Info("VRChat", "Favorites synced.");
                break;
            case "avatarDatabasePasUpdate": Logs.Info("Database", "Prismic PAS database updated."); break;
            case "updateInstall": Logs.Warn("Updater", "Update install started."); break;
        }
    }

    private static void LogCommandFailure(string command, Exception ex)
    {
        if (command is "logsList" or "logsFolder") return;
        var area = command.StartsWith("vrchat", StringComparison.OrdinalIgnoreCase) ? "VRChat"
            : command.StartsWith("avatarDatabase", StringComparison.OrdinalIgnoreCase) ? "Database"
            : command.Contains("Group", StringComparison.OrdinalIgnoreCase) ? "Groups"
            : command.Contains("Avatar", StringComparison.OrdinalIgnoreCase) ? "Avatars"
            : "App";
        Logs.Error(area, $"{command} failed.", ex.Message);
        if (command.Equals("vrchatSyncFavorites", StringComparison.OrdinalIgnoreCase))
        {
            AppData.RecordSyncFailure(ex.Message);
        }
    }

    private static VrChatSessionState LogoutAndResetSyncedGroups()
    {
        Pipeline?.Stop();
        var session = VrChat.Logout();
        Store.ResetSyncedGroupsToDefaults();
        return session;
    }

    private static VrChatPipelineStatus PipelineStop()
    {
        Pipeline?.Stop();
        return Pipeline?.Status() ?? VrChatPipelineStatus.Stopped;
    }

    private static async Task<SyncedAvatarOrderApplyResult> ApplySyncedAvatarOrderWithCloseBlock(SyncedAvatarOrderInput input)
    {
        SyncedOrderCloseBlocked = true;
        UpdateSyncedOrderProgress(new SyncedAvatarOrderProgress(input.GroupId, "starting", "Starting synced order save...", 0, input.AvatarIds?.Count ?? 0));
        try
        {
            return await Store.ApplySyncedGroupAvatarOrderAsync(input, VrChat, UpdateSyncedOrderProgress);
        }
        finally
        {
            SyncedOrderCloseBlocked = false;
        }
    }

    private static object CloseApp()
    {
        MainWindowClosing = true;
        AppWindow?.Close();
        return new { closing = true };
    }

    private static object OpenFolder(string path)
    {
        var folder = File.Exists(path) ? Path.GetDirectoryName(path)! : path;
        if (Directory.Exists(folder))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", folder) { UseShellExecute = true });
        }
        return new { path = folder };
    }

    private static ExportResult ExportJson(ExportJsonInput input)
    {
        Directory.CreateDirectory(AppPaths.ExportDirectory);
        var baseName = string.IsNullOrWhiteSpace(input.FileName) ? "VRCNeph Export" : input.FileName.Trim();
        foreach (var c in Path.GetInvalidFileNameChars()) baseName = baseName.Replace(c, '-');
        if (!baseName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) baseName += ".json";
        var path = Path.Combine(AppPaths.ExportDirectory, baseName);
        if (File.Exists(path))
        {
            var stem = Path.GetFileNameWithoutExtension(baseName);
            var ext = Path.GetExtension(baseName);
            var stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss");
            path = Path.Combine(AppPaths.ExportDirectory, $"{stem}-{stamp}{ext}");
        }
        File.WriteAllText(path, JsonSerializer.Serialize(input.Payload, ProgramJson.Options));
        return new ExportResult(path);
    }

    private static void CloseEarlierInstancesForNewLaunch()
    {
        LaunchHandoffMutex = new Mutex(false, LaunchHandoffMutexName);
        List<Process> earlierInstances = [];
        try
        {
            LaunchHandoffMutexHeld = LaunchHandoffMutex.WaitOne(TimeSpan.FromSeconds(10));
            if (!LaunchHandoffMutexHeld) throw new InvalidOperationException("Another VRCNeph launch is already in progress. Wait a moment, then open VRCNeph again.");
        }
        catch (AbandonedMutexException)
        {
            LaunchHandoffMutexHeld = true;
        }

        try
        {
            var currentProcessId = Environment.ProcessId;
            var currentExe = Process.GetCurrentProcess().MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe)) return;

            earlierInstances = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(currentExe))
                .Where(process => process.Id != currentProcessId)
                .Where(process =>
                {
                    try
                    {
                        // The installed app can be replaced between launches. Reading
                        // MainModule in that moment is not reliable, which allowed a
                        // second real VRCNeph window to slip through. The process name
                        // and its exact main-window title distinguish it from the
                        // separate "VRCNeph Overlay" helper.
                        return !process.HasExited
                            && process.MainWindowTitle.Equals("VRCNeph", StringComparison.OrdinalIgnoreCase);
                    }
                    catch
                    {
                        return false;
                    }
                })
                .ToList();

            Logs.Info("App", $"Found {earlierInstances.Count} earlier VRCNeph main window(s) to close.");

            foreach (var process in earlierInstances)
            {
                try
                {
                    if (!process.CloseMainWindow()) Logs.Warn("App", $"Could not request close for VRCNeph process {process.Id}.");
                }
                catch { }
            }

            var deadline = DateTimeOffset.UtcNow.AddSeconds(8);
            while (earlierInstances.Any(process =>
            {
                try { return !process.HasExited; }
                catch { return false; }
            }) && DateTimeOffset.UtcNow < deadline)
            {
                Thread.Sleep(100);
            }

            var stillRunning = earlierInstances.Any(process =>
            {
                try { return !process.HasExited; }
                catch { return false; }
            });
            if (stillRunning)
            {
                throw new InvalidOperationException("Another VRCNeph window is still closing. Wait for it to finish, then open VRCNeph again.");
            }
        }
        finally
        {
            foreach (var process in earlierInstances) process.Dispose();
        }
    }

    private static void ReleaseLaunchHandoffMutex()
    {
        var mutex = LaunchHandoffMutex;
        LaunchHandoffMutex = null;
        if (mutex is null) return;
        try
        {
            if (LaunchHandoffMutexHeld) mutex.ReleaseMutex();
        }
        finally
        {
            LaunchHandoffMutexHeld = false;
            mutex.Dispose();
        }
    }

    private static object OpenGame()
    {
        Process.Start(new ProcessStartInfo("steam://run/438100//--no-vr") { UseShellExecute = true });
        return new { ok = true };
    }

    private static object ShowOverlay()
    {
        if (!Settings.Get().OverlayEnabled) return OverlayStatus(false);
        var current = OverlayHostStateStore.Read();
        OverlayHostStateStore.Write(IsOverlayNoticeActive(current)
            ? current with { PanelVisible = true }
            : OverlayHostState.Panel);
        EnsureOverlayHost();
        return OverlayStatus(true);
    }

    private static object ShowEquipNotice(AvatarInput avatar)
    {
        if (!Settings.Get().OverlayEnabled) return new { shown = false };
        var settings = Settings.Get();
        var avatarId = string.IsNullOrWhiteSpace(avatar.AvatarId) ? avatar.Id : avatar.AvatarId;
        var notice = new AvatarEquipNotice(
            avatarId?.Trim() ?? "",
            avatar.Name?.Trim() ?? "",
            avatar.AuthorName?.Trim() ?? "",
            avatar.ThumbnailImageUrl?.Trim() ?? "",
            avatar.ImageUrl?.Trim() ?? "",
            avatar.ImageOverridePath?.Trim() ?? "",
            avatar.ReleaseStatus?.Trim() ?? "",
            avatar.Platforms?.Trim() ?? "",
            settings.ThemeColor,
            settings.PanelColor,
            settings.OverlayOpacity);
        var current = OverlayHostStateStore.Read();
        OverlayHostStateStore.Write(new OverlayHostState(
            "notice",
            notice,
            Guid.NewGuid().ToString("N"),
            DateTimeOffset.UtcNow.AddSeconds(5),
            IsOverlayPanelVisible(current)));
        EnsureOverlayHost();
        return new { shown = true };
    }

    private static object HideOverlay()
    {
        var current = OverlayHostStateStore.Read();
        OverlayHostStateStore.Write(IsOverlayNoticeActive(current)
            ? current with { PanelVisible = false }
            : OverlayHostState.Hidden);
        return OverlayStatus(false);
    }

    private static object ToggleOverlay()
    {
        if (!Settings.Get().OverlayEnabled) return OverlayStatus(false);
        lock (OverlayGate)
        {
            if (IsOverlayPanelVisible(OverlayHostStateStore.Read()))
            {
                return HideOverlay();
            }
        }
        return ShowOverlay();
    }

    private static bool IsOverlayNoticeActive(OverlayHostState state) =>
        state.Mode.Equals("notice", StringComparison.OrdinalIgnoreCase)
        && state.Notice is not null
        && (state.ExpiresAt is null || state.ExpiresAt > DateTimeOffset.UtcNow);

    private static bool IsOverlayPanelVisible(OverlayHostState state) =>
        state.PanelVisible || state.Mode.Equals("panel", StringComparison.OrdinalIgnoreCase);

    private static void EnsureOverlayHost()
    {
        lock (OverlayGate)
        {
            if (OverlayProcess is not null && !OverlayProcess.HasExited) return;
            var exe = Process.GetCurrentProcess().MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) exe = Path.Combine(AppContext.BaseDirectory, "VRCNeph.exe");
            if (!File.Exists(exe)) throw new InvalidOperationException("Could not find VRCNeph.exe to start the overlay host.");

            var processName = Path.GetFileNameWithoutExtension(exe);
            foreach (var existing in Process.GetProcessesByName(processName))
            {
                try
                {
                    if (existing.Id != Environment.ProcessId
                        && !existing.HasExited
                        && string.Equals(existing.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase)
                        && existing.MainWindowTitle.Equals("VRCNeph Overlay", StringComparison.OrdinalIgnoreCase))
                    {
                        OverlayProcess = existing;
                        return;
                    }
                }
                catch { }
                finally
                {
                    if (OverlayProcess?.Id != existing.Id) existing.Dispose();
                }
            }

            // Start one persistent helper process. Its normal transparent
            // surface is initialized once, then the host state controls whether
            // the panel or notice is shown.
            OverlayProcess = Process.Start(new ProcessStartInfo(exe) { Arguments = "--overlay", UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory, WindowStyle = ProcessWindowStyle.Normal });
            if (OverlayProcess is not null)
            {
                OverlayProcess.EnableRaisingEvents = true;
                var startedProcess = OverlayProcess;
                OverlayProcess.Exited += (_, _) =>
                {
                    lock (OverlayGate)
                    {
                        if (ReferenceEquals(OverlayProcess, startedProcess)) OverlayProcess = null;
                    }
                };
            }
            Logs.Info("App", OverlayProcess is null ? "Overlay host failed to start." : $"Overlay host started as process {OverlayProcess.Id}.");
        }
    }

    private static OverlayHostState GetOverlayHostState()
    {
        var state = OverlayHostStateStore.Read();
        if (state.ExpiresAt is { } expiresAt && expiresAt <= DateTimeOffset.UtcNow)
        {
            state = IsOverlayPanelVisible(state) ? OverlayHostState.Panel : OverlayHostState.Hidden;
            OverlayHostStateStore.Write(state);
        }

        // The overlay polls this endpoint frequently. Reapplying native bounds
        // on every poll would overwrite an in-progress drag or resize, so only
        // apply when visibility or the notice token actually changes.
        var hostMode = IsOverlayPanelVisible(state) || IsOverlayNoticeActive(state) ? "visible" : "hidden";
        var noticeToken = IsOverlayNoticeActive(state) ? state.Token : "";
        var panelVisible = IsOverlayPanelVisible(state);
        if (!string.Equals(OverlayAppliedHostMode, hostMode, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(OverlayAppliedHostToken, noticeToken, StringComparison.Ordinal) ||
            OverlayAppliedPanelVisible != panelVisible)
        {
            ApplyOverlayHostState(state);
        }
        return state;
    }

    private static void StartOverlayHostStateWatcher()
    {
        StopOverlayHostStateWatcher();
        Directory.CreateDirectory(AppPaths.RootDirectory);
        OverlayHostStateWatcher = new FileSystemWatcher(AppPaths.RootDirectory, Path.GetFileName(AppPaths.OverlayHostStatePath))
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            EnableRaisingEvents = true
        };
        FileSystemEventHandler changed = (_, _) => ScheduleOverlayHostStateRefresh();
        RenamedEventHandler renamed = (_, _) => ScheduleOverlayHostStateRefresh();
        OverlayHostStateWatcher.Changed += changed;
        OverlayHostStateWatcher.Created += changed;
        OverlayHostStateWatcher.Renamed += renamed;
        ScheduleOverlayHostStateRefresh();
    }

    private static void StopOverlayHostStateWatcher()
    {
        OverlayHostStateWatcher?.Dispose();
        OverlayHostStateWatcher = null;
        OverlayHostStateTimer?.Dispose();
        OverlayHostStateTimer = null;
    }

    private static void ScheduleOverlayHostStateRefresh()
    {
        OverlayHostStateTimer?.Dispose();
        OverlayHostStateTimer = new System.Threading.Timer(_ =>
        {
            var state = GetOverlayHostState();
            SendOverlayEvent("overlayHostState", state);
        }, null, 50, Timeout.Infinite);
    }

    private static void StartOverlaySettingsPreviewWatcher()
    {
        StopOverlaySettingsPreviewWatcher();
        Directory.CreateDirectory(AppPaths.RootDirectory);
        OverlaySettingsPreviewWatcher = new FileSystemWatcher(AppPaths.RootDirectory, Path.GetFileName(AppPaths.OverlaySettingsPreviewPath))
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            EnableRaisingEvents = true
        };
        FileSystemEventHandler changed = (_, _) => ScheduleOverlaySettingsPreviewRefresh();
        RenamedEventHandler renamed = (_, _) => ScheduleOverlaySettingsPreviewRefresh();
        OverlaySettingsPreviewWatcher.Changed += changed;
        OverlaySettingsPreviewWatcher.Created += changed;
        OverlaySettingsPreviewWatcher.Renamed += renamed;
        ScheduleOverlaySettingsPreviewRefresh();
    }

    private static void StopOverlaySettingsPreviewWatcher()
    {
        OverlaySettingsPreviewWatcher?.Dispose();
        OverlaySettingsPreviewWatcher = null;
        lock (OverlaySettingsPreviewGate)
        {
            OverlaySettingsPreviewTimer?.Dispose();
            OverlaySettingsPreviewTimer = null;
        }
    }

    private static void ScheduleOverlaySettingsPreviewRefresh()
    {
        lock (OverlaySettingsPreviewGate)
        {
            OverlaySettingsPreviewTimer?.Dispose();
            OverlaySettingsPreviewTimer = new System.Threading.Timer(_ =>
            {
                SendOverlaySettingsPreviewFromFile();
                lock (OverlaySettingsPreviewGate)
                {
                    OverlaySettingsPreviewTimer?.Dispose();
                    OverlaySettingsPreviewTimer = null;
                }
            }, null, 5, Timeout.Infinite);
        }
    }

    private static void SendOverlaySettingsPreviewFromFile()
    {
        if (OverlayWindowClosing || !File.Exists(AppPaths.OverlaySettingsPreviewPath)) return;
        try
        {
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.OverlaySettingsPreviewPath), ProgramJson.Options);
            if (settings is null) return;
            if (!OverlayWebReady)
            {
                lock (OverlaySettingsPreviewGate) PendingOverlaySettingsPreview = settings;
                return;
            }
            SendOverlayEvent("overlaySettingsPreview", settings);
        }
        catch
        {
        }
    }

    private static void SendPendingOverlaySettingsPreview()
    {
        AppSettings? settings;
        lock (OverlaySettingsPreviewGate)
        {
            settings = PendingOverlaySettingsPreview;
            PendingOverlaySettingsPreview = null;
        }
        if (settings is not null) SendOverlayEvent("overlaySettingsPreview", settings);
    }

    private static void ApplyOverlayHostState(OverlayHostState state, bool force = false)
    {
        if (!OperatingSystem.IsWindows() || OverlayWindowHandle == IntPtr.Zero) return;

        var hostMode = IsOverlayPanelVisible(state) || IsOverlayNoticeActive(state) ? "visible" : "hidden";
        var noticeToken = IsOverlayNoticeActive(state) ? state.Token : "";
        var panelVisible = IsOverlayPanelVisible(state);
        // Keep the normal transparent host alive until the WebView has sent its
        // first message. Hiding it before that handshake can prevent WebView2
        // from completing initialization, leaving F8 with no usable surface.
        // A requested panel/notice is allowed through immediately; the hidden
        // state is applied as soon as the page is ready.
        if (!OverlayWebReady && hostMode == "hidden") return;
        if (!force && string.Equals(OverlayAppliedHostMode, hostMode, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(OverlayAppliedHostToken, noticeToken, StringComparison.Ordinal) &&
            OverlayAppliedPanelVisible == panelVisible) return;
        try
        {
            ApplyOverlayInteractionStyle(panelVisible, IsOverlayNoticeActive(state));
            if (hostMode == "hidden")
            {
                ShowWindowAsync(OverlayWindowHandle, SwHide);
                OverlayAppliedHostMode = hostMode;
                OverlayAppliedHostToken = noticeToken;
                OverlayAppliedPanelVisible = panelVisible;
                OverlayLayoutSnapshot = OverlayLayout.Empty;
                SendOverlayEvent("overlayLayout", OverlayLayout.Empty);
                return;
            }

            var layout = BuildOverlayLayout(state);
            ApplyOverlayLayout(layout);
            // Reassert the native hit-testing state after Photino applies the
            // visible bounds. This is done only on a host-state transition,
            // never for every drag/resize motion.
            ApplyOverlayInteractionStyle(panelVisible, IsOverlayNoticeActive(state));
            OverlayAppliedHostMode = hostMode;
            OverlayAppliedHostToken = noticeToken;
            OverlayAppliedPanelVisible = panelVisible;
            OverlayLayoutSnapshot = layout;
            SendOverlayEvent("overlayLayout", layout);
        }
        catch (Exception ex)
        {
            Logs.Warn("App", "Could not apply the overlay host mode.", ex.Message);
        }
    }

    private static OverlayLayout BuildOverlayLayout(OverlayHostState state, int? panelXOverride = null, int? panelYOverride = null, int? panelWidthOverride = null, int? panelHeightOverride = null)
    {
        var settings = Settings.Get();
        var display = GetOverlayDisplayBounds();
        var panelVisible = IsOverlayPanelVisible(state);
        var noticeVisible = IsOverlayNoticeActive(state);
        var panelWidth = Math.Clamp(panelWidthOverride ?? settings.OverlayWidth, 360, 900);
        var panelHeight = Math.Clamp(panelHeightOverride ?? settings.OverlayHeight, OverlayMinHeight, OverlayMaxHeight);
        var savedScreen = System.Windows.Forms.Screen.FromPoint(new Point(settings.OverlayX, settings.OverlayY));
        var savedBounds = savedScreen?.Bounds ?? display;
        var panelX = panelXOverride ?? display.Left + (settings.OverlayX - savedBounds.Left);
        var panelY = panelYOverride ?? display.Top + (settings.OverlayY - savedBounds.Top);
        var noticeWidth = 430;
        var noticeHeight = 124;
        var noticeX = display.Left + Math.Max(0, (display.Width - noticeWidth) / 2);
        var noticeY = display.Bottom - noticeHeight - 8;

        var hostLeft = int.MaxValue;
        var hostTop = int.MaxValue;
        var hostRight = int.MinValue;
        var hostBottom = int.MinValue;
        void Include(int x, int y, int width, int height)
        {
            hostLeft = Math.Min(hostLeft, x);
            hostTop = Math.Min(hostTop, y);
            hostRight = Math.Max(hostRight, x + width);
            hostBottom = Math.Max(hostBottom, y + height);
        }
        // Keep the shared host anchored to the panel location while a notice
        // is active, even when the panel itself is hidden.  This means F8 can
        // toggle without moving the notice between two different host
        // rectangles; the native region below still exposes only the visible
        // surface for hit testing.
        if (panelVisible || noticeVisible) Include(panelX, panelY, panelWidth, panelHeight);
        if (noticeVisible) Include(noticeX, noticeY, noticeWidth, noticeHeight);
        if (hostLeft == int.MaxValue) return OverlayLayout.Empty;

        return new OverlayLayout(
            hostLeft,
            hostTop,
            Math.Max(1, hostRight - hostLeft),
            Math.Max(1, hostBottom - hostTop),
            panelX,
            panelY,
            panelWidth,
            panelHeight,
            noticeX,
            noticeY,
            noticeWidth,
            noticeHeight,
            panelVisible,
            noticeVisible);
    }

    private static OverlayLayout BuildOverlayMotionLayout(OverlayHostState state, OverlayLayout current, int panelX, int panelY, int panelWidth, int panelHeight)
    {
        // Motion updates already have the current screen/layout. Reusing it
        // avoids rescanning every process and monitor on every pointer event.
        var noticeVisible = IsOverlayNoticeActive(state);
        var hostLeft = panelX;
        var hostTop = panelY;
        var hostRight = panelX + panelWidth;
        var hostBottom = panelY + panelHeight;
        if (noticeVisible)
        {
            hostLeft = Math.Min(hostLeft, current.NoticeX);
            hostTop = Math.Min(hostTop, current.NoticeY);
            hostRight = Math.Max(hostRight, current.NoticeX + current.NoticeWidth);
            hostBottom = Math.Max(hostBottom, current.NoticeY + current.NoticeHeight);
        }
        return new OverlayLayout(
            hostLeft,
            hostTop,
            Math.Max(1, hostRight - hostLeft),
            Math.Max(1, hostBottom - hostTop),
            panelX,
            panelY,
            panelWidth,
            panelHeight,
            current.NoticeX,
            current.NoticeY,
            current.NoticeWidth,
            current.NoticeHeight,
            true,
            noticeVisible);
    }

    private static void ApplyOverlayLayout(OverlayLayout layout)
    {
        if (layout == OverlayLayout.Empty || OverlayWindowHandle == IntPtr.Zero) return;
        var window = OverlayWindow;
        var previous = OverlayLayoutSnapshot;
        var hasPrevious = previous != OverlayLayout.Empty;
        var positionChanged = !hasPrevious || previous.HostX != layout.HostX || previous.HostY != layout.HostY;
        var sizeChanged = !hasPrevious || previous.HostWidth != layout.HostWidth || previous.HostHeight != layout.HostHeight;
        if (positionChanged) window?.SetLocation(new Point(layout.HostX, layout.HostY));
        if (sizeChanged) window?.SetSize(new Size(layout.HostWidth, layout.HostHeight));
        SetWindowPos(OverlayWindowHandle, HwndTopmost, layout.HostX, layout.HostY, layout.HostWidth, layout.HostHeight, SwpNoActivate | SwpShowWindow);
        ShowWindowAsync(OverlayWindowHandle, SwShowNoActivate);
    }

    private static void ApplyOverlayInteractionStyle(bool panelVisible, bool noticeVisible)
    {
        if (!OperatingSystem.IsWindows() || OverlayWindowHandle == IntPtr.Zero) return;
        // Keep Photino's layered host in both visible modes so the transparent
        // page background and rounded CSS corners continue to composite with
        // the desktop. The panel becomes interactive by dropping click-through
        // and no-activate only; removing WS_EX_LAYERED exposes the native black
        // host rectangle behind the WebView.
        var exStyle = (long)GetWindowLongPtr(OverlayWindowHandle, GwlExStyle) | WsExToolWindow | WsExNoActivate;
        if (panelVisible)
        {
            exStyle |= WsExLayered;
            exStyle &= ~(long)(WsExTransparent | WsExNoActivate);
        }
        else if (noticeVisible)
        {
            // Keep the established transparent, pointer-pass-through notice
            // path when the panel itself is hidden.
            exStyle |= WsExTransparent | WsExLayered;
        }
        SetWindowLongPtr(OverlayWindowHandle, GwlExStyle, (nint)exStyle);
        SetWindowPos(OverlayWindowHandle, HwndTopmost, 0, 0, 0, 0,
            SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow | SwpFrameChanged);
    }

    private static void CloseOverlay()
    {
        FlushOverlayBounds();
        Process? process;
        lock (OverlayGate)
        {
            process = OverlayProcess;
            OverlayProcess = null;
        }

        if (process is null) return;
        try
        {
            if (!process.HasExited)
            {
                process.CloseMainWindow();
                if (!process.WaitForExit(1200)) process.Kill(entireProcessTree: true);
            }
        }
        catch { }
        finally { process.Dispose(); }
    }

    internal static bool CloseOverlaysForUpdate()
    {
        var currentProcessId = Environment.ProcessId;
        var currentExe = Process.GetCurrentProcess().MainModule?.FileName ?? Path.Combine(AppContext.BaseDirectory, "VRCNeph.App.exe");
        var overlays = new Dictionary<int, Process>();

        lock (OverlayGate)
        {
            if (OverlayProcess is not null && !OverlayProcess.HasExited)
            {
                overlays[OverlayProcess.Id] = OverlayProcess;
            }
        }

        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(currentExe)))
        {
            try
            {
                if (process.Id == currentProcessId || process.HasExited) { process.Dispose(); continue; }
                var path = process.MainModule?.FileName ?? "";
                if (!path.Equals(currentExe, StringComparison.OrdinalIgnoreCase) ||
                    !process.MainWindowTitle.Equals("VRCNeph Overlay", StringComparison.OrdinalIgnoreCase))
                {
                    process.Dispose();
                    continue;
                }
                if (overlays.TryGetValue(process.Id, out var tracked))
                {
                    if (!ReferenceEquals(tracked, process)) process.Dispose();
                }
                else overlays[process.Id] = process;
            }
            catch
            {
                process.Dispose();
            }
        }

        foreach (var overlay in overlays.Values)
        {
            try
            {
                if (!TryCloseOverlayProcessForUpdate(overlay))
                {
                    Logs.Warn("Updater", $"Overlay process {overlay.Id} did not close before update.");
                    return false;
                }
            }
            catch
            {
                return false;
            }
            finally
            {
                if (overlay.HasExited) overlay.Dispose();
            }
        }

        lock (OverlayGate)
        {
            if (OverlayProcess is null || OverlayProcess.HasExited)
            {
                OverlayProcess?.Dispose();
                OverlayProcess = null;
            }
        }
        return true;
    }

    private static bool TryCloseOverlayProcessForUpdate(Process overlay)
    {
        try
        {
            if (overlay.HasExited) return true;

            // The overlay helper is intentionally hidden, so Windows may report
            // no main window and CloseMainWindow() can return false even though
            // this is the process we own. Give it a graceful close request when
            // possible, then use the same force-close fallback as normal shutdown.
            try { overlay.CloseMainWindow(); }
            catch { }

            if (!overlay.WaitForExit(1500))
            {
                try { overlay.Kill(entireProcessTree: true); }
                catch { }
                if (!overlay.WaitForExit(3000) && !overlay.HasExited) return false;
            }

            return overlay.HasExited;
        }
        catch
        {
            try { return overlay.HasExited; }
            catch { return false; }
        }
    }

    private static object OverlayStatus(bool open) => new
    {
        open,
        hotkey = Settings.Get().OverlayHotkey,
        panels = new[] { "avatars", "friends" }
    };

    private static object PreviewOverlaySettings(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.RootDirectory);
            var temporaryPath = AppPaths.OverlaySettingsPreviewPath + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(settings, ProgramJson.Options));
            File.Move(temporaryPath, AppPaths.OverlaySettingsPreviewPath, true);
        }
        catch { }
        return new { ok = true };
    }

    private static async Task<object> BuildOverlaySnapshotAsync()
    {
        var lib = Store.GetLibrary();
        var favoriteLimits = await TryOverlayValueAsync(async () => await VrChat.GetFavoriteLimitsAsync(), VrChatFavoriteLimits.Default) ?? VrChatFavoriteLimits.Default;
        var session = await TryOverlayValueAsync(async () => await VrChat.GetSessionAsync(), null as VrChatSessionState);
        var hasVrcPlus = session?.User is not null && HasOverlaySupporterTag(session.User);
        var avatarFavoriteGroupLimit = favoriteLimits.AvatarGroupLimit;
        var avatarFavoritePerGroupLimit = favoriteLimits.AvatarPerGroupLimit;
        var groups = lib.Groups
            .OrderBy(group => group.Order)
            .Select(group =>
            {
                var count = lib.Avatars.Count(avatar => avatar.GroupId == group.Id);
                var synced = IsOverlaySyncedAvatarGroup(group.Id);
                var avatarIds = lib.Avatars
                    .Where(avatar => avatar.GroupId == group.Id && !string.IsNullOrWhiteSpace(avatar.AvatarId))
                    .Select(avatar => avatar.AvatarId)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var avatars = lib.Avatars
                    .Where(avatar => avatar.GroupId == group.Id)
                    .OrderBy(avatar => avatar.Order)
                    .ThenBy(avatar => avatar.Name)
                    .Take(80)
                    .Select(OverlayAvatar)
                    .ToList();

                return new
                {
                    group.Id,
                    group.Name,
                    group.Description,
                    group.Icon,
                    syncSource = group.SyncSource,
                    count,
                    limit = synced ? avatarFavoritePerGroupLimit : 0,
                    avatarIds,
                    synced,
                    managed = IsOverlayManagedAvatarGroup(group.Id),
                    canAccess = CanAccessOverlayAvatarGroup(group.Id, avatarFavoriteGroupLimit, hasVrcPlus),
                    avatars
                };
            })
            .Where(group => !ShouldHideOverlayAvatarGroup(group.Id, group.count, group.canAccess))
            .ToList();

        var sessionLocation = await BuildOverlayLocationAsync();
        var friendGroups = await TryOverlayFetchAsync(async () =>
        {
            var friendsResult = await VrChat.GetFriendsAsync(new PageInput(80, 0));
            var favoriteResult = await TryFavoriteFriendsAsync();
            var favoriteGroups = await TryFavoriteFriendGroupsAsync();
            return BuildOverlayFriendGroups(friendsResult.Friends, favoriteResult.Friends, favoriteGroups.Groups, favoriteLimits.FriendPerGroupLimit);
        });
        return new
        {
            generatedAt = DateTimeOffset.Now,
            settings = Settings.Get(),
            avatarGroups = groups,
            friendGroups,
            friends = friendGroups.SelectMany(GroupItems).Take(80).ToList(),
            session = sessionLocation
        };
    }

    private static object OverlayAvatar(AvatarFavorite avatar)
    {
        return new
        {
            id = avatar.AvatarId,
            localId = avatar.Id,
            avatar.Name,
            avatar.AuthorName,
            imageUrl = string.IsNullOrWhiteSpace(avatar.ThumbnailImageUrl) ? avatar.ImageUrl : avatar.ThumbnailImageUrl,
            fullImageUrl = avatar.ImageUrl,
            avatar.ReleaseStatus,
            avatar.Platforms,
            avatar.Source,
            avatar.CreatedAt,
            avatar.UpdatedAt,
            avatar.Order
        };
    }

    private static bool CanAccessOverlayAvatarGroup(string groupId, int favoriteGroupLimit, bool hasVrcPlus)
    {
        var match = System.Text.RegularExpressions.Regex.Match(groupId, @"^vrc_avatars(?<index>\d+)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success || !int.TryParse(match.Groups["index"].Value, out var index)) return true;
        return index <= 1 || (hasVrcPlus && index <= Math.Max(1, favoriteGroupLimit));
    }

    private static bool IsOverlaySyncedAvatarGroup(string groupId) =>
        groupId.StartsWith("vrc_", StringComparison.OrdinalIgnoreCase);

    private static bool IsOverlayManagedAvatarGroup(string groupId) =>
        groupId.Equals("unfavorite_avatars", StringComparison.OrdinalIgnoreCase) ||
        groupId.Equals("recent_avatars", StringComparison.OrdinalIgnoreCase) ||
        groupId.Equals("deleted_avatars", StringComparison.OrdinalIgnoreCase) ||
        groupId.Equals("uploaded_avatars", StringComparison.OrdinalIgnoreCase) ||
        groupId.Equals("updated_avatars", StringComparison.OrdinalIgnoreCase);

    private static bool ShouldHideOverlayAvatarGroup(string groupId, int count, bool canAccess)
    {
        var isVrcPlusGroup = System.Text.RegularExpressions.Regex.IsMatch(groupId, @"^vrc_avatars([2-9]|\d{2,})$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return isVrcPlusGroup && !canAccess && count <= 0;
    }

    private static bool HasOverlaySupporterTag(VrChatUserSummary user) =>
        (user.Tags ?? "")
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(tag => tag.Contains("system_supporter", StringComparison.OrdinalIgnoreCase) || tag.Contains("supporter", StringComparison.OrdinalIgnoreCase));

    private sealed record OverlayLocation(bool Found, string Room, string Location, string WorldId, string InstanceId, string Timestamp, string Message);

    private static async Task<OverlayLocation> BuildOverlayLocationAsync()
    {
        var location = await TryOverlayValueAsync(async () => await VrChat.GetCurrentLocationAsync(), new VrChatCurrentLocationResult("", "", "", null))
            ?? new VrChatCurrentLocationResult("", "", "", null);
        var latest = SafeLatestWorldLocation();
        return new OverlayLocation(
            !string.IsNullOrWhiteSpace(location.WorldId) || latest.Found,
            location.World?.Name ?? latest.Room,
            string.IsNullOrWhiteSpace(location.Location) ? latest.Location : location.Location,
            string.IsNullOrWhiteSpace(location.WorldId) ? latest.WorldId : location.WorldId,
            location.InstanceId,
            latest.Timestamp,
            latest.Message);
    }

    private static object OverlayFriend(VrChatFriendSummary friend)
    {
        var imageUrl = !string.IsNullOrWhiteSpace(friend.ProfilePicOverrideThumbnail) ? friend.ProfilePicOverrideThumbnail
            : !string.IsNullOrWhiteSpace(friend.ProfilePicOverride) ? friend.ProfilePicOverride
            : !string.IsNullOrWhiteSpace(friend.UserIcon) ? friend.UserIcon
            : !string.IsNullOrWhiteSpace(friend.ProfileImageUrl) ? friend.ProfileImageUrl
            : friend.ImageUrl;
        return new
        {
            friend.Id,
            friend.DisplayName,
            friend.Status,
            friend.StatusDescription,
            friend.Location,
            friend.WorldId,
            imageUrl,
            friend.IsOnline,
            friend.Presence,
            friend.State,
            friend.Tags,
            friend.LastPlatform,
            friend.CurrentAvatarName,
            friend.CurrentAvatarThumbnailImageUrl,
            friend.FavoriteTags,
            friend.IsFriend,
            friend.IsBlocked,
            friend.ProfileImageUrl,
            friend.ProfilePicOverride,
            friend.ProfilePicOverrideThumbnail,
            friend.UserIcon,
            friend.Bio,
            friend.DateJoined,
            friend.LastLogin,
            friend.DeveloperType,
            friend.Pronouns,
            friend.AgeVerificationStatus,
            friend.RepresentedGroupId,
            friend.RepresentedGroupName,
            friend.RepresentedGroupShortCode,
            friend.RepresentedGroupMemberCount,
            friend.RepresentedGroupImageUrl,
            friend.BioLinks,
            friend.AllowAvatarCopying
        };
    }

    private static List<object> BuildOverlayFriendGroups(List<VrChatFriendSummary> friends, List<VrChatFriendSummary> favoriteFriends, List<VrChatFavoriteGroupSummary> favoriteGroups, int favoritePerGroupLimit)
    {
        var byId = new Dictionary<string, VrChatFriendSummary>(StringComparer.OrdinalIgnoreCase);
        foreach (var friend in friends)
        {
            if (string.IsNullOrWhiteSpace(friend.Id)) continue;
            byId[friend.Id] = friend;
        }
        foreach (var favorite in favoriteFriends)
        {
            if (string.IsNullOrWhiteSpace(favorite.Id)) continue;
            if (byId.TryGetValue(favorite.Id, out var existing))
            {
                // The friends endpoint carries presence metadata, while the
                // favorites endpoint carries the actual favorite-group tags.
                // Keep the live friend record but restore those real tags so
                // named groups can be populated in the overlay.
                byId[favorite.Id] = existing with
                {
                    FavoriteTags = string.IsNullOrWhiteSpace(favorite.FavoriteTags) ? existing.FavoriteTags : favorite.FavoriteTags
                };
            }
            else byId[favorite.Id] = favorite;
        }
        var all = byId.Values.ToList();
        var groups = new List<object>
        {
            new { id = "all", name = "All", count = all.Count, friends = all.Take(100).Select(OverlayFriend).ToList() }
        };
        // Keep the aggregate favorites view available even when VRChat returns
        // favorite membership without usable tag metadata. Named favorite
        // groups are added below when their tags can be matched.
        var favoriteIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var favoriteItems = favoriteFriends
            .Where(friend => !string.IsNullOrWhiteSpace(friend.Id) && favoriteIds.Add(friend.Id))
            .Select(friend => byId.TryGetValue(friend.Id, out var item) ? item : null)
            .Where(friend => friend is not null)
            .Cast<VrChatFriendSummary>()
            .ToList();
        if (favoriteItems.Count > 0)
        {
            groups.Add(new { id = "favorites", name = "All", count = favoriteItems.Count, limit = favoritePerGroupLimit, friends = favoriteItems.Take(100).Select(OverlayFriend).ToList() });
        }
        var orderedTags = favoriteGroups.Select(group => group.Name).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        orderedTags.AddRange(favoriteFriends.SelectMany(friend => SplitTags(friend.FavoriteTags)).Where(tag => !orderedTags.Contains(tag, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase));
        foreach (var tag in orderedTags)
        {
            var items = all.Where(friend => SplitTags(friend.FavoriteTags).Contains(tag, StringComparer.OrdinalIgnoreCase)).ToList();
            if (items.Count == 0) continue;
            var label = favoriteGroups.FirstOrDefault(group => group.Name.Equals(tag, StringComparison.OrdinalIgnoreCase))?.DisplayName;
            groups.Add(new { id = tag, name = string.IsNullOrWhiteSpace(label) ? FavoriteGroupLabel(tag, "Favorite Friends") : label, count = items.Count, limit = favoritePerGroupLimit, friends = items.Take(100).Select(OverlayFriend).ToList() });
        }
        return groups;
    }

    private static List<object> GroupItems(object group)
    {
        var type = group.GetType();
        return type.GetProperty("friends")?.GetValue(group) as List<object>
            ?? [];
    }

    private static List<string> SplitTags(string tags) =>
        string.IsNullOrWhiteSpace(tags) ? [] : tags.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();

    private static string FavoriteGroupLabel(string tag, string fallback)
    {
        var text = string.IsNullOrWhiteSpace(tag) ? fallback : tag.Trim();
        text = Regex.Replace(text, "^worlds?(\\d+)$", "Worlds $1", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, "^friends?\\d*$", fallback, RegexOptions.IgnoreCase);
        text = Regex.Replace(text, "^favorite_?", "", RegexOptions.IgnoreCase).Replace("_", " ");
        text = Regex.Replace(text.Trim(), "\\b\\w", match => match.Value.ToUpperInvariant());
        return string.IsNullOrWhiteSpace(text) ? fallback : text;
    }

    private static async Task<List<object>> TryOverlayFetchAsync(Func<Task<List<object>>> fetch)
    {
        try { return await fetch(); }
        catch (Exception ex)
        {
            Logs.Warn("App", "Overlay live panel fetch failed.", ex.Message);
            return [];
        }
    }

    private static async Task<T?> TryOverlayValueAsync<T>(Func<Task<T>> fetch, T? fallback = default)
    {
        try { return await fetch(); }
        catch (Exception ex)
        {
            Logs.Warn("App", "Overlay live value fetch failed.", ex.Message);
            return fallback;
        }
    }

    private static async Task<VrChatFavoriteGroupsResult> TryFavoriteFriendGroupsAsync()
    {
        try { return await VrChat.GetFavoriteFriendGroupsAsync(new PageInput(100, 0)); }
        catch { return new VrChatFavoriteGroupsResult([], false); }
    }

    private static async Task<VrChatFriendListResult> TryFavoriteFriendsAsync()
    {
        try
        {
            var friends = new List<VrChatFriendSummary>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var offset = 0;
            while (offset < 1000)
            {
                var page = await VrChat.GetFavoriteFriendsAsync(new PageInput(100, offset));
                if (page.Friends.Count == 0) break;
                foreach (var friend in page.Friends)
                {
                    if (string.IsNullOrWhiteSpace(friend.Id) || !seen.Add(friend.Id)) continue;
                    friends.Add(friend);
                }
                if (!page.HasMore) break;
                offset += page.Friends.Count;
            }
            return new VrChatFriendListResult(friends, false);
        }
        catch { return new VrChatFriendListResult([], false); }
    }

    private static object MoveOverlayWindow(OverlayMoveInput input)
    {
        lock (OverlayWindowManipulationGate)
        {
            if (!OperatingSystem.IsWindows() || OverlayWindowHandle == IntPtr.Zero) return new { ok = false };
            var state = OverlayHostStateStore.Read();
            if (!IsOverlayPanelVisible(state)) return new { ok = false };
            var current = OverlayLayoutSnapshot == OverlayLayout.Empty ? BuildOverlayLayout(state) : OverlayLayoutSnapshot;
            var x = current.PanelX + Math.Clamp(input.Dx, -2000, 2000);
            var y = current.PanelY + Math.Clamp(input.Dy, -2000, 2000);
            SaveOverlayBounds(x, y, current.PanelWidth, current.PanelHeight);
            var layout = BuildOverlayMotionLayout(state, current, x, y, current.PanelWidth, current.PanelHeight);
            ApplyOverlayLayout(layout);
            OverlayLayoutSnapshot = layout;
            SendOverlayEvent("overlayLayout", layout);
            return new { ok = true, x, y };
        }
    }

    private static object ResizeOverlayWindow(OverlayResizeInput input)
    {
        lock (OverlayWindowManipulationGate)
        {
            if (!OperatingSystem.IsWindows() || OverlayWindowHandle == IntPtr.Zero) return new { ok = false };
            var state = OverlayHostStateStore.Read();
            if (!IsOverlayPanelVisible(state)) return new { ok = false };
            var current = OverlayLayoutSnapshot == OverlayLayout.Empty ? BuildOverlayLayout(state) : OverlayLayoutSnapshot;
            var currentHeight = current.PanelHeight;
            var edges = (input.Edges ?? "").Trim().ToLowerInvariant();
            var hasDelta = input.Dx != 0 || input.Dy != 0;
            var topEdge = edges.Contains('n');
            var bottomEdge = edges.Contains('s');
            var height = hasDelta
                ? Math.Clamp(currentHeight + (topEdge ? -input.Dy : bottomEdge ? input.Dy : 0), OverlayMinHeight, OverlayMaxHeight)
                : Math.Clamp(input.Height, OverlayMinHeight, OverlayMaxHeight);
            var x = current.PanelX;
            var y = hasDelta && topEdge ? current.PanelY + currentHeight - height : current.PanelY;
            SaveOverlayBounds(x, y, current.PanelWidth, height);
            var layout = BuildOverlayMotionLayout(state, current, x, y, current.PanelWidth, height);
            ApplyOverlayLayout(layout);
            OverlayLayoutSnapshot = layout;
            SendOverlayEvent("overlayLayout", layout);
            return new { ok = true, x, y, width = current.PanelWidth, height };
        }
    }

    private static object BeginNativeOverlayResize(OverlayResizeInput input)
    {
        if (!OperatingSystem.IsWindows() || OverlayWindowHandle == IntPtr.Zero || OverlayWindow is null)
            return new { ok = false };

        var state = OverlayHostStateStore.Read();
        // A native resize changes the host itself, so use it only when the host
        // contains the panel alone. The short-lived notice keeps the existing
        // shared-host fallback so its screen position cannot be dragged.
        if (!IsOverlayPanelVisible(state) || IsOverlayNoticeActive(state))
            return new { ok = false };

        var edges = (input.Edges ?? "s").Trim().ToLowerInvariant();
        var hitTest = edges.Contains('n') ? HtTop : HtBottom;
        var window = OverlayWindow;
        var handle = OverlayWindowHandle;
        window.Invoke(() =>
        {
            lock (OverlayWindowManipulationGate)
            {
                try
                {
                    var current = OverlayLayoutSnapshot == OverlayLayout.Empty ? BuildOverlayLayout(state) : OverlayLayoutSnapshot;
                    if (!GetCursorPos(out var cursor)) return;
                    var cursorPosition = (nint)(unchecked((uint)(ushort)cursor.X) |
                        (unchecked((uint)(ushort)cursor.Y) << 16));
                    OverlayNativeSizing = true;
                    ReleaseCapture();
                    // WM_NCLBUTTONDOWN requires the real screen-space pointer
                    // coordinates. Passing zero starts the native sizing loop
                    // from (0,0), which eventually separates the tracked edge
                    // from the physical cursor and can end the drag early.
                    SendMessage(handle, WmNcLButtonDown, (nint)hitTest, cursorPosition);

                    if (!GetWindowRect(handle, out var rect)) return;
                    var height = Math.Clamp(rect.Bottom - rect.Top, OverlayMinHeight, OverlayMaxHeight);
                    var x = rect.Left;
                    var y = rect.Top;
                    SaveOverlayBounds(x, y, current.PanelWidth, height);
                    var layout = BuildOverlayMotionLayout(state, current, x, y, current.PanelWidth, height);
                    OverlayLayoutSnapshot = layout;
                    SendOverlayEvent("overlayLayout", layout);
                }
                catch (Exception ex)
                {
                    Logs.Warn("App", "Could not complete native overlay resize.", ex.Message);
                }
                finally
                {
                    OverlayNativeSizing = false;
                }
            }
        });
        return new { ok = true };
    }

    private static nint OverlayWindowSubclass(nint hWnd, uint message, nint wParam, nint lParam, nuint subclassId, nuint referenceData)
    {
        if (message == WmSizing && OverlayNativeSizing && lParam != IntPtr.Zero)
        {
            var rect = Marshal.PtrToStructure<WindowRect>(lParam);
            var height = Math.Clamp(rect.Bottom - rect.Top, OverlayMinHeight, OverlayMaxHeight);
            if ((int)wParam == WmszTop)
                rect.Top = rect.Bottom - height;
            else if ((int)wParam == WmszBottom)
                rect.Bottom = rect.Top + height;
            Marshal.StructureToPtr(rect, lParam, false);
            return (nint)1;
        }

        if (message == WmNcDestroy)
        {
            RemoveWindowSubclass(hWnd, OverlayWindowSubclassCallback, subclassId);
            OverlayWindowSubclassInstalled = false;
        }
        return DefSubclassProc(hWnd, message, wParam, lParam);
    }

    private static object SetOverlayTextInputMode(bool active)
    {
        if (!OperatingSystem.IsWindows() || OverlayWindowHandle == IntPtr.Zero) return new { ok = false };
        try
        {
            var exStyle = GetWindowLongPtr(OverlayWindowHandle, GwlExStyle);
            var panelInteractive = IsOverlayPanelVisible(OverlayHostStateStore.Read());
            var value = active || panelInteractive
                ? (long)exStyle & ~WsExNoActivate | WsExToolWindow
                : (long)exStyle | WsExNoActivate | WsExToolWindow;
            SetWindowLongPtr(OverlayWindowHandle, GwlExStyle, (nint)value);
            if (active)
            {
                SetWindowPos(OverlayWindowHandle, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpShowWindow | SwpFrameChanged);
                SetForegroundWindow(OverlayWindowHandle);
            }
            else
            {
                SetWindowPos(OverlayWindowHandle, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow | SwpFrameChanged);
            }
            return new { ok = true, active };
        }
        catch (Exception ex)
        {
            return new { ok = false, error = ex.Message };
        }
    }

    private static void SaveOverlayBounds(int x, int y, int width, int height)
    {
        lock (OverlayBoundsSaveGate)
        {
            PendingOverlayBounds = (
                Math.Clamp(x, -10000, 10000),
                Math.Clamp(y, -10000, 10000),
                OverlayFixedWidth,
                Math.Clamp(height, OverlayMinHeight, OverlayMaxHeight));
            OverlayBoundsSaveTimer ??= new System.Threading.Timer(_ => FlushOverlayBounds(), null, Timeout.Infinite, Timeout.Infinite);
            OverlayBoundsSaveTimer.Change(180, Timeout.Infinite);
        }
    }

    private static void FlushOverlayBounds()
    {
        (int x, int y, int width, int height)? pending;
        lock (OverlayBoundsSaveGate)
        {
            pending = PendingOverlayBounds;
            PendingOverlayBounds = null;
            OverlayBoundsSaveTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
        if (!pending.HasValue) return;
        try
        {
            var bounds = pending.Value;
            var settings = Settings.Get();
            Settings.Save(settings with
            {
                OverlayX = bounds.x,
                OverlayY = bounds.y,
                OverlayWidth = bounds.width,
                OverlayHeight = bounds.height
            });
        }
        catch
        {
        }
    }

    private static OverlayLocation SafeLatestWorldLocation()
    {
        try
        {
            var latest = VrChatLogWatcher.LatestWorldLocation();
            return new OverlayLocation(latest.Found, latest.WorldName, latest.Location, latest.WorldId, "", latest.Timestamp, latest.Message);
        }
        catch
        {
            return new OverlayLocation(false, "", "", "", "", "", "No session data available.");
        }
    }

    private static void ApplyOverlayWindowStyle(PhotinoWindow window)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var handle = window.WindowHandle;
            if (handle == IntPtr.Zero) return;
            if (!OverlayWindowSubclassInstalled)
            {
                OverlayWindowSubclassInstalled = SetWindowSubclass(handle, OverlayWindowSubclassCallback, 1, 0);
                if (!OverlayWindowSubclassInstalled)
                    Logs.Warn("App", "Could not install native overlay resize bounds.", Marshal.GetLastWin32Error().ToString());
            }
            var exStyle = GetWindowLongPtr(handle, GwlExStyle);
            SetWindowLongPtr(handle, GwlExStyle, (nint)((long)exStyle | WsExToolWindow | WsExNoActivate));
            // Keep the real transparent surface alive while WebView2 starts.
            // The first host-state message hides it again if no overlay is
            // requested, so this is not a second visible overlay window.
            ShowWindowAsync(handle, SwShowNoActivate);
            SetWindowPos(handle, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow | SwpFrameChanged);
        }
        catch
        {
        }
    }

    private static object BackgroundFolder(BackgroundInput input)
    {
        if (!string.IsNullOrWhiteSpace(input.GroupId)) Store.EnsureGroupExists(input.GroupId);
        return new { path = Background.Folder(input.GroupId, Store.GroupName(input.GroupId)) };
    }

    private static object ImportBackgrounds(BackgroundInput input)
    {
        if (!string.IsNullOrWhiteSpace(input.GroupId)) Store.EnsureGroupExists(input.GroupId);
        var result = Background.Import(input.GroupId, Store.GroupName(input.GroupId));
        if (!string.IsNullOrWhiteSpace(input.GroupId))
        {
            Store.SetGroupBackgroundFolder(input.GroupId, BackgroundStore.HasGroupBackground(input.GroupId, Store.GroupName(input.GroupId)));
        }
        return result;
    }

    private static object ClearBackgrounds(BackgroundInput input)
    {
        if (!string.IsNullOrWhiteSpace(input.GroupId)) Store.EnsureGroupExists(input.GroupId);
        var result = Background.Clear(input.GroupId, Store.GroupName(input.GroupId));
        if (!string.IsNullOrWhiteSpace(input.GroupId)) Store.SetGroupBackgroundFolder(input.GroupId, false);
        return result;
    }

    private static object PickGroupIcon()
    {
        string icon = "";
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var dialog = new OpenFileDialog
                {
                    Title = "Choose Group Icon",
                    Filter = "Image files|*.png;*.jpg;*.jpeg;*.gif;*.bmp|All files|*.*",
                    Multiselect = false,
                    CheckFileExists = true
                };
                if (dialog.ShowDialog() == DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.FileName))
                {
                    icon = BuildGroupIconDataUrl(dialog.FileName);
                }
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (error is not null) throw error;
        if (string.IsNullOrWhiteSpace(icon))
        {
            return new { canceled = true, icon = "" };
        }

        return new { canceled = false, icon };
    }
    private static string BuildGroupIconDataUrl(string path)
    {
        using var source = Image.FromFile(path);
        using var canvas = new Bitmap(64, 64);
        canvas.SetResolution(96, 96);
        using (var graphics = Graphics.FromImage(canvas))
        {
            graphics.Clear(Color.Transparent);
            graphics.CompositingQuality = CompositingQuality.HighQuality;
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.SmoothingMode = SmoothingMode.HighQuality;
            var scale = Math.Min(64f / source.Width, 64f / source.Height);
            var width = Math.Max(1, (int)Math.Round(source.Width * scale));
            var height = Math.Max(1, (int)Math.Round(source.Height * scale));
            var x = (64 - width) / 2;
            var y = (64 - height) / 2;
            graphics.DrawImage(source, x, y, width, height);
        }

        using var stream = new MemoryStream();
        canvas.Save(stream, ImageFormat.Png);
        return $"data:image/png;base64,{Convert.ToBase64String(stream.ToArray())}";
    }

    private static object ListBackups()
    {
        return Store.ListGroupBackups();
    }

    private static async Task<LibraryData> SelectAndLogAvatarAsync(string id)
    {
        await VrChat.SelectAvatarAsync(id);
        try
        {
            return Store.SaveRecentAvatar(await VrChat.FetchAvatarAsync(id));
        }
        catch
        {
            return Store.SaveRecentAvatar(new AvatarInput
            {
                AvatarId = id,
                Name = id,
                SourceUrl = $"https://vrchat.com/home/avatar/{id}",
                Source = "vrchat-recent"
            });
        }
    }

    private static void RunUpdateHelper(string[] args)
    {
        string? newExe = null;
        try
        {
            var marker = Array.FindIndex(args, arg => arg.Equals("--apply-update", StringComparison.OrdinalIgnoreCase));
            if (marker < 0 || args.Length != marker + 5)
            {
                throw new InvalidOperationException("The update helper arguments were invalid.");
            }

            if (!int.TryParse(args[marker + 1], out var parentPid) || parentPid <= 0)
            {
                throw new InvalidOperationException("The update helper parent process was invalid.");
            }

            newExe = Path.GetFullPath(args[marker + 2]);
            var targetExe = Path.GetFullPath(args[marker + 3]);
            var expectedHash = args[marker + 4].Trim();
            if (!File.Exists(newExe) || !Path.GetFileName(newExe).StartsWith("VRCNeph-update-", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The downloaded update file was missing.");
            }
            var targetName = Path.GetFileName(targetExe);
            if (!targetName.Equals("VRCNeph.exe", StringComparison.OrdinalIgnoreCase)
                && !targetName.Equals("VRCNeph.App.exe", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The update target was invalid.");
            }
            if (!Regex.IsMatch(expectedHash, "^[0-9A-Fa-f]{64}$"))
            {
                throw new InvalidOperationException("The downloaded update hash was invalid.");
            }

            try
            {
                using var parent = Process.GetProcessById(parentPid);
                parent.WaitForExit(TimeSpan.FromSeconds(15));
            }
            catch (ArgumentException)
            {
                // The main app already exited before the helper started.
            }

            const int attemptCount = 12;
            Exception? lastError = null;
            var updated = false;
            for (var attempt = 1; attempt <= attemptCount; attempt++)
            {
                try
                {
                    File.Copy(newExe, targetExe, overwrite: true);
                    var actualHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(targetExe)));
                    if (!actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException("The copied update did not match its downloaded hash.");
                    }

                    updated = true;
                    break;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    if (attempt < attemptCount) Thread.Sleep(TimeSpan.FromSeconds(1));
                }
            }

            if (updated)
            {
                try { File.Delete(AppPaths.UpdateFailureStatusPath); } catch { }
            }
            else
            {
                var detail = lastError?.Message ?? "unknown error";
                try
                {
                    File.WriteAllText(AppPaths.UpdateFailureStatusPath,
                        $"VRCNeph could not finish its update after {attemptCount} attempts. Close any VRCNeph windows and install the latest VRCNeph.exe from GitHub manually. Details: {detail}");
                }
                catch { }
            }

            try
            {
                Process.Start(new ProcessStartInfo(targetExe)
                {
                    WorkingDirectory = Path.GetDirectoryName(targetExe) ?? AppContext.BaseDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = false,
                    WindowStyle = ProcessWindowStyle.Normal
                });
            }
            catch { }
        }
        catch (Exception ex)
        {
            try { File.WriteAllText(AppPaths.UpdateFailureStatusPath, $"VRCNeph's update helper failed: {ex.Message}"); } catch { }
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(newExe))
            {
                try { File.Delete(newExe); } catch { }
            }
        }
    }

    private static T GetPayload<T>(ApiRequest request) =>
        request.Payload.Deserialize<T>(ProgramJson.Options) ?? throw new InvalidOperationException("Could not parse request payload.");
}

internal sealed class AppUpdateClient(string owner, string repository)
{
    private static readonly HttpClient Client = new();
    private readonly string _owner = owner;
    private readonly string _repository = repository;

    public static AppVersionInfo CurrentVersionInfo(string owner, string repository) =>
        new(CurrentVersion, $"https://github.com/{owner}/{repository}/releases/latest");

    public static AppUpdateFailureStatus ConsumeFailureStatus()
    {
        var path = AppPaths.UpdateFailureStatusPath;
        if (!File.Exists(path)) return new AppUpdateFailureStatus(false, "");
        try
        {
            var message = File.ReadAllText(path).Trim();
            File.Delete(path);
            return new AppUpdateFailureStatus(!string.IsNullOrWhiteSpace(message), message);
        }
        catch
        {
            return new AppUpdateFailureStatus(false, "");
        }
    }

    public async Task<AppUpdateInfo> CheckAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{_owner}/{_repository}/releases/latest");
        request.Headers.UserAgent.ParseAdd("VRCNeph-Updater");
        using var response = await Client.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return await CheckRawRepositoryAsync();
        }
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"GitHub update check returned {(int)response.StatusCode}.");

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        var tag = ReadString(root, "tag_name") ?? "";
        var latestVersion = NormalizeVersion(tag);
        var releaseUrl = ReadString(root, "html_url") ?? $"https://github.com/{_owner}/{_repository}/releases/latest";
        var assetUrl = FindExeAssetUrl(root);
        var hasUpdate = IsNewer(latestVersion, CurrentVersion);
        var notes = hasUpdate && string.IsNullOrWhiteSpace(assetUrl) ? "Latest release has no VRCNeph.exe asset." : "";
        return new AppUpdateInfo(hasUpdate, CurrentVersion, latestVersion, releaseUrl, assetUrl, notes);
    }

    private async Task<AppUpdateInfo> CheckRawRepositoryAsync()
    {
        var projectUrl = $"https://raw.githubusercontent.com/{_owner}/{_repository}/main/Source/VRCNeph.csproj";
        using var request = new HttpRequestMessage(HttpMethod.Get, projectUrl);
        request.Headers.UserAgent.ParseAdd("VRCNeph-Updater");
        using var response = await Client.SendAsync(request);
        if (!response.IsSuccessStatusCode)
        {
            return new AppUpdateInfo(false, CurrentVersion, "", $"https://github.com/{_owner}/{_repository}", "", $"No public update source was found for {_owner}/{_repository}.");
        }

        var project = await response.Content.ReadAsStringAsync();
        var match = System.Text.RegularExpressions.Regex.Match(project, @"<Version>(?<version>[^<]+)</Version>", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var latestVersion = match.Success ? NormalizeVersion(match.Groups["version"].Value) : "";
        var assetUrl = $"https://raw.githubusercontent.com/{_owner}/{_repository}/main/VRCNeph.exe";
        var hasUpdate = IsNewer(latestVersion, CurrentVersion);
        return new AppUpdateInfo(hasUpdate, CurrentVersion, latestVersion, $"https://github.com/{_owner}/{_repository}", assetUrl, "");
    }

    public async Task<AppUpdateInstallResult> InstallAsync()
    {
        var info = await CheckAsync();
        if (!info.UpdateAvailable) return new AppUpdateInstallResult(false, "No update is available.");
        if (string.IsNullOrWhiteSpace(info.AssetUrl)) throw new InvalidOperationException("Latest release does not include VRCNeph.exe.");
        if (!Program.CloseOverlaysForUpdate())
        {
            throw new InvalidOperationException("VRCNeph's overlay is still running. Close the overlay and try the update again.");
        }

        var tempExe = Path.Combine(Path.GetTempPath(), $"VRCNeph-update-{Guid.NewGuid():N}.exe");
        using (var request = new HttpRequestMessage(HttpMethod.Get, info.AssetUrl))
        {
            request.Headers.UserAgent.ParseAdd("VRCNeph-Updater");
            using var response = await Client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync();
            await using var target = File.Create(tempExe);
            await source.CopyToAsync(target);
        }

        var currentExe = Environment.GetEnvironmentVariable("VRCNEPH_LAUNCHER_PATH");
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
        {
            currentExe = Process.GetCurrentProcess().MainModule?.FileName ?? Path.Combine(AppContext.BaseDirectory, "VRCNeph.App.exe");
        }
        var expectedHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(tempExe)));
        var helperExe = Process.GetCurrentProcess().MainModule?.FileName
            ?? Path.Combine(AppContext.BaseDirectory, "VRCNeph.App.exe");
        var helperStart = new ProcessStartInfo(helperExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        helperStart.ArgumentList.Add("--apply-update");
        helperStart.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        helperStart.ArgumentList.Add(tempExe);
        helperStart.ArgumentList.Add(currentExe);
        helperStart.ArgumentList.Add(expectedHash);
        Process.Start(helperStart);

        _ = Task.Run(async () =>
        {
            await Task.Delay(400);
            Environment.Exit(0);
        });
        return new AppUpdateInstallResult(true, $"Updating to {info.LatestVersion}. VRCNeph will restart.");
    }

    private static string CurrentVersion =>
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ??
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ??
        "0.0.0";

    private static string NormalizeVersion(string version) => version.Trim().TrimStart('v', 'V');

    private static bool IsNewer(string latest, string current)
    {
        if (!Version.TryParse(NormalizeVersion(latest), out var latestVersion)) return false;
        if (!Version.TryParse(NormalizeVersion(current), out var currentVersion)) return false;
        return latestVersion > currentVersion;
    }

    private static string FindExeAssetUrl(JsonElement release)
    {
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return "";
        foreach (var asset in assets.EnumerateArray())
        {
            var name = ReadString(asset, "name") ?? "";
            if (!name.Equals("VRCNeph.exe", StringComparison.OrdinalIgnoreCase)) continue;
            return ReadString(asset, "browser_download_url") ?? "";
        }
        return "";
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

internal sealed record AppVersionInfo(string CurrentVersion, string ReleaseUrl);
internal sealed record AppUpdateInfo(bool UpdateAvailable, string CurrentVersion, string LatestVersion, string ReleaseUrl, string AssetUrl, string Notes);
internal sealed record AppUpdateInstallResult(bool Restarting, string Message);
internal sealed record AppUpdateFailureStatus(bool HasFailure, string Message);
internal sealed record BackupFileInfo(string Name, string DisplayName, string Path, long Size, DateTime LastModified, string Reason, string GroupId, string BackupType);
internal sealed record BackupListResult(string Folder, List<BackupFileInfo> Files);
internal sealed record AccountBackupFileInfo(string Name, string Path, long Size, DateTime LastModified, DateTimeOffset CreatedAt, string Reason, int GroupCount, int AvatarCount, int FriendCount = 0, int FavoriteFriendCount = 0, int WorldCount = 0, int UploadedWorldCount = 0);
internal sealed record AccountBackupListResult(string Folder, int Retention, List<AccountBackupFileInfo> Files);
internal sealed record AccountBackupResult(string Path, DateTimeOffset CreatedAt, int GroupCount, int AvatarCount, string Reason, int Retention, int FriendCount = 0, int FavoriteFriendCount = 0, int WorldCount = 0, int UploadedWorldCount = 0);
internal sealed record GroupBackupFile(string Path, string Name, string GroupId, string DisplayName, string Reason, string BackupType, DateTime LastWriteTimeUtc, long Size);

internal sealed class AvatarStore
{
    private readonly AppDataStore _appData = AppDataStore.Shared;
    private const int AccountBackupRetention = 5;
    private const int SyncedGroupBackupRetention = 5;
    private const int LocalGroupBackupRetention = 5;
    private const int SystemGroupBackupRetention = 5;
    private const int BackupMaxAgeDays = 60;
    private const string SyncedBackupFolderName = "Synced Groups";
    private const string LocalBackupFolderName = "Local Groups";
    private const string DeletedBackupFolderName = "Deleted Groups";
    private const string SystemBackupFolderName = "System Groups";
    private const int DefaultSyncedGroupCount = 1;
    private const int SyncedGroupAvatarLimit = 50;
    private const string UnfavoriteAvatarGroupId = "unfavorite_avatars";
    private const string UnfavoriteAvatarGroupName = "Unfavorited";
    private const string RecentAvatarGroupId = "recent_avatars";
    private const string RecentAvatarGroupName = "Recent Avatars";
    private const string DeletedAvatarGroupId = "deleted_avatars";
    private const string DeletedAvatarGroupName = "Deleted Avatars";
    private const string UploadedAvatarGroupId = "uploaded_avatars";
    private const string UploadedAvatarGroupName = "Uploaded Avatars";
    private const string VrChatFavoritesSyncSource = "vrchat-favorites";
    private const string VrChatUploadedAvatarsSyncSource = "vrchat-uploaded-avatars";
    private const string UpdatedAvatarGroupId = "updated_avatars";
    private const string UpdatedAvatarGroupName = "Updated Avatars";
    private static readonly string[] AvatarImageExtensions = [".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp"];
    private readonly string _dataDirectory = AppPaths.GroupsDirectory;
    private readonly string _exportDirectory = AppPaths.ExportDirectory;
    private readonly string _backupDirectory = AppPaths.BackupsDirectory;
    private readonly string _accountBackupDirectory = AppPaths.AccountBackupsDirectory;
    private readonly string _libraryPath;
    private readonly object _gate = new();

    public AvatarStore()
    {
        AppPaths.EnsureInitialized();
        Directory.CreateDirectory(_dataDirectory);
        Directory.CreateDirectory(_exportDirectory);
        Directory.CreateDirectory(_backupDirectory);
        Directory.CreateDirectory(_accountBackupDirectory);
        _libraryPath = Path.Combine(_dataDirectory, "library.json");
        if (!File.Exists(_libraryPath))
        {
            Save(CreateDefaultLibrary());
        }
        else
        {
            Save(Load());
        }
        PruneGroupBackups();
        PruneAccountBackups();
    }

    public LibraryData GetLibrary() { lock (_gate) return Load(); }
    public string GroupName(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "";
        lock (_gate) return Load().Groups.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase))?.Name ?? "";
    }
    public LibraryData ResetSyncedGroupsToDefaults()
    {
        lock (_gate)
        {
            var lib = Load();
            ResetSyncedGroupsToDefaults(lib, DateTimeOffset.UtcNow);
            Save(lib);
            return lib;
        }
    }
    public LibraryData CreateGroup(GroupInput input)
    {
        lock (_gate)
        {
            var lib = Load();
            var now = DateTimeOffset.UtcNow;
            var groupId = NewId("grp");
            var groupName = CleanRequired(input.Name, "Group name");
            lib.Groups.Add(new AvatarGroup { Id = groupId, Name = groupName, Description = input.Description?.Trim() ?? "", Icon = CleanGroupIcon(input.Icon), BackgroundFolder = NormalizeGroupBackgroundFolder(groupId, groupName, input.BackgroundFolder), BackgroundEffect = CleanBackgroundEffect(input.BackgroundEffect), Order = NextGroupOrder(lib), CreatedAt = now, UpdatedAt = now });
            Save(lib);
            return lib;
        }
    }
    public LibraryData UpdateGroup(GroupInput input)
    {
        lock (_gate)
        {
            var lib = Load();
            var group = lib.Groups.FirstOrDefault(x => x.Id == input.Id) ?? throw new InvalidOperationException("Group not found.");
            var locked = IsPinnedSystemGroupId(group.Id) || IsSyncedGroupId(group.Id);
            var cleanName = CleanRequired(input.Name, "Group name");
            var cleanDescription = input.Description?.Trim() ?? "";
            if (locked && (!group.Name.Equals(cleanName, StringComparison.Ordinal) || !(group.Description ?? "").Equals(cleanDescription, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException(IsSyncedFavoriteGroupId(group.Id) ? "Rename synced VRChat groups in VRChat." : "That system group cannot be renamed.");
            }
            var originalName = group.Name;
            if (!locked)
            {
                group.Name = cleanName;
                group.Description = cleanDescription;
            }
            group.Icon = CleanGroupIcon(input.Icon);
            group.BackgroundEffect = CleanBackgroundEffect(input.BackgroundEffect ?? group.BackgroundEffect);
            if (!string.IsNullOrWhiteSpace(input.BackgroundFolder)) group.BackgroundFolder = NormalizeGroupBackgroundFolder(group.Id, group.Name, input.BackgroundFolder);
            if (!locked && !originalName.Equals(group.Name, StringComparison.Ordinal) && BackgroundStore.HasGroupBackground(group.Id, originalName))
            {
                BackgroundStore.MoveGroupBackground(group.Id, originalName, group.Name);
                group.BackgroundFolder = RelativeGroupBackgroundFolder(group.Id, group.Name);
            }
            group.UpdatedAt = DateTimeOffset.UtcNow;
            Save(lib);
            return lib;
        }
    }
    public void EnsureGroupExists(string id)
    {
        lock (_gate)
        {
            var lib = Load();
            _ = lib.Groups.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? throw new InvalidOperationException("Group not found.");
        }
    }
    public LibraryData SetGroupBackgroundFolder(string id, bool hasBackground)
    {
        lock (_gate)
        {
            var lib = Load();
            var group = lib.Groups.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? throw new InvalidOperationException("Group not found.");
            group.BackgroundFolder = hasBackground ? RelativeGroupBackgroundFolder(group.Id, group.Name) : "";
            group.UpdatedAt = DateTimeOffset.UtcNow;
            Save(lib);
            return lib;
        }
    }
    public LibraryData DeleteGroup(string id)
    {
        lock (_gate)
        {
            var lib = Load();
            if (lib.Groups.Count <= 1) throw new InvalidOperationException("Keep at least one group.");
            if (IsPinnedSystemGroupId(id)) throw new InvalidOperationException("That system group cannot be deleted.");
            if (IsSyncedGroupId(id)) throw new InvalidOperationException("Synced VRChat groups cannot be deleted.");
            var group = lib.Groups.FirstOrDefault(x => x.Id == id) ?? throw new InvalidOperationException("Group not found.");
            if (lib.Avatars.Any(x => x.GroupId == id) || BackgroundStore.HasGroupBackground(id, group.Name)) WriteGroupBackup(lib, group, "deleted");
            var removedGroupIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { group.Id };
            lib.Groups.RemoveAll(x => x.Id == id);
            lib.Avatars.RemoveAll(x => x.GroupId == id);
            NormalizeOrders(lib);
            Save(lib, removedGroupIds);
            BackgroundStore.DeleteGroupBackground(id, group.Name);
            return lib;
        }
    }
    public LibraryData CopyGroup(string id)
    {
        lock (_gate)
        {
            var lib = Load();
            var source = lib.Groups.FirstOrDefault(x => x.Id == id) ?? throw new InvalidOperationException("Group not found.");
            if (IsPinnedSystemGroupId(source.Id)) throw new InvalidOperationException("That system group cannot be copied.");
            var now = DateTimeOffset.UtcNow;
            var groupId = NewId("grp");
            var group = new AvatarGroup { Id = groupId, Name = UniqueGroupName(lib, $"{source.Name} Copy"), Description = source.Description, Icon = source.Icon, BackgroundFolder = "", BackgroundEffect = CleanBackgroundEffect(source.BackgroundEffect), Order = NextGroupOrder(lib), CreatedAt = now, UpdatedAt = now };
            group.BackgroundFolder = BackgroundStore.CopyGroupBackground(source.Id, groupId, source.Name, group.Name) ? RelativeGroupBackgroundFolder(group.Id, group.Name) : "";
            lib.Groups.Add(group);
            var order = 0;
            foreach (var avatar in lib.Avatars.Where(x => x.GroupId == source.Id).OrderBy(x => x.Order).ToList())
            {
                lib.Avatars.Add(CloneAvatar(avatar, groupId, now, order++));
            }
            Save(lib);
            return lib;
        }
    }
    public LibraryData CopyGroupToExisting(CopyGroupToExistingInput input)
    {
        lock (_gate)
        {
            var lib = Load();
            var source = lib.Groups.FirstOrDefault(x => x.Id == input.Id) ?? throw new InvalidOperationException("Source group not found.");
            var target = lib.Groups.FirstOrDefault(x => x.Id == input.TargetGroupId) ?? throw new InvalidOperationException("Target group not found.");
            if (IsPinnedSystemGroupId(source.Id)) throw new InvalidOperationException("That system group cannot be copied.");
            if (source.Id.Equals(target.Id, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Choose a different target group.");
            var replaceSynced = input.Replace && IsSyncedGroupId(target.Id) && !IsPinnedSystemGroupId(target.Id);
            if (!replaceSynced && (IsSyncedGroupId(target.Id) || IsPinnedSystemGroupId(target.Id))) throw new InvalidOperationException("Choose a local group.");

            var now = DateTimeOffset.UtcNow;
            var sourceAvatars = lib.Avatars
                .Where(x => x.GroupId.Equals(source.Id, StringComparison.OrdinalIgnoreCase))
                .OrderBy(x => x.Order)
                .ThenBy(x => x.CreatedAt)
                .ToList();
            if (replaceSynced)
            {
                var uniqueAvatarIds = sourceAvatars
                    .Select(x => x.AvatarId)
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count();
                if (uniqueAvatarIds > SyncedGroupAvatarLimit) throw new InvalidOperationException($"Synced VRChat favorite groups can only contain {SyncedGroupAvatarLimit} avatars.");
                WriteGroupBackup(lib, target, "pre-replace");
                lib.Avatars.RemoveAll(x => x.GroupId.Equals(target.Id, StringComparison.OrdinalIgnoreCase));
                var replaceOrder = 0;
                foreach (var avatar in sourceAvatars)
                {
                    lib.Avatars.Add(CloneAvatar(avatar, target.Id, now, replaceOrder++));
                }
                target.UpdatedAt = now;
                Save(lib);
                return lib;
            }

            var copied = 0;
            foreach (var avatar in sourceAvatars)
            {
                if (AvatarExistsInGroup(lib, target.Id, avatar.AvatarId, avatar.Id)) continue;
                lib.Avatars.Add(CloneAvatar(avatar, target.Id, now, NextAvatarOrder(lib, target.Id)));
                copied++;
            }
            if (copied == 0) throw new InvalidOperationException("All avatars from that group are already in the target group.");
            Save(lib);
            return lib;
        }
    }
    public LibraryData SetGroupReorderLock(GroupLockInput input)
    {
        lock (_gate)
        {
            var lib = Load();
            _ = lib.Groups.FirstOrDefault(x => x.Id == input.Id) ?? throw new InvalidOperationException("Group not found.");
            throw new InvalidOperationException("Only local groups can be reordered. VRChat and system groups stay pinned.");
        }
    }
    public LibraryData ReorderGroup(ReorderInput input)
    {
        lock (_gate)
        {
            var lib = Load();
            var groups = lib.Groups.OrderBy(x => x.Order).ThenBy(x => x.CreatedAt).ToList();
            var group = groups.FirstOrDefault(x => x.Id == input.Id) ?? throw new InvalidOperationException("Group not found.");
            if (IsGroupReorderLocked(group)) throw new InvalidOperationException("Unlock that group before moving it.");
            var movableGroups = groups.Where(x => !IsGroupReorderLocked(x)).ToList();
            var movableSlotOrders = movableGroups.Select(x => x.Order).ToList();
            movableGroups.Remove(group);
            movableGroups.Insert(Math.Clamp(input.Position - 1, 0, movableGroups.Count), group);
            var now = DateTimeOffset.UtcNow;
            for (var i = 0; i < movableGroups.Count; i++)
            {
                movableGroups[i].Order = movableSlotOrders[i];
                movableGroups[i].UpdatedAt = now;
            }
            Save(lib);
            return lib;
        }
    }
    public LibraryData SaveAvatar(AvatarInput input)
    {
        lock (_gate)
        {
            var lib = Load();
            if (lib.Groups.All(x => x.Id != input.GroupId)) throw new InvalidOperationException("Choose a valid group.");
            var now = DateTimeOffset.UtcNow;
            var avatar = !string.IsNullOrWhiteSpace(input.Id) ? lib.Avatars.FirstOrDefault(x => x.Id == input.Id) : null;
            var cleanAvatarId = input.AvatarId?.Trim() ?? "";
            if (avatar is null && !string.IsNullOrWhiteSpace(cleanAvatarId))
            {
                avatar = lib.Avatars.FirstOrDefault(x =>
                    x.GroupId.Equals(input.GroupId, StringComparison.OrdinalIgnoreCase) &&
                    x.AvatarId.Equals(cleanAvatarId, StringComparison.OrdinalIgnoreCase));
                if (avatar is not null) PlaceAvatarAtTop(lib, avatar, input.GroupId);
            }
            var oldGroupId = avatar?.GroupId ?? "";
            if ((avatar is null || !avatar.GroupId.Equals(input.GroupId, StringComparison.OrdinalIgnoreCase)) && IsPinnedSystemGroupId(input.GroupId))
            {
                throw new InvalidOperationException("Unfavorited, Recent, and Deleted groups are managed automatically.");
            }
            if (avatar is not null && AvatarExistsInGroup(lib, input.GroupId, cleanAvatarId, avatar.Id))
            {
                throw new InvalidOperationException("That avatar is already in the group.");
            }
            EnsureSyncedGroupCapacity(lib, input.GroupId, avatar?.Id ?? input.Id, cleanAvatarId);
            if (avatar is null)
            {
                avatar = new AvatarFavorite { Id = NewId("local"), CreatedAt = now, Order = 0, Source = input.Source?.Trim() ?? "" };
                lib.Avatars.Add(avatar);
                PlaceAvatarAtTop(lib, avatar, input.GroupId);
            }
            else if (!oldGroupId.Equals(input.GroupId, StringComparison.OrdinalIgnoreCase))
            {
                PlaceAvatarAtTop(lib, avatar, input.GroupId);
            }
            FillAvatar(avatar, input, now);
            Save(lib);
            return lib;
        }
    }
    public LibraryData UnfavoriteAvatar(string id, bool archive = true)
    {
        lock (_gate)
        {
            var lib = Load();
            var avatar = lib.Avatars.FirstOrDefault(x => x.Id == id);
            var now = DateTimeOffset.UtcNow;
            if (archive && avatar is not null && !IsPinnedSystemGroupId(avatar.GroupId))
            {
                ArchiveUnfavoritedAvatar(lib, avatar, now);
            }
            lib.Avatars.RemoveAll(x => x.Id == id);
            if (avatar is not null && !lib.Avatars.Any(item => item.ImageOverridePath.Equals(avatar.ImageOverridePath, StringComparison.OrdinalIgnoreCase))) DeleteAvatarImageFile(avatar.ImageOverridePath);
            Save(lib);
            return lib;
        }
    }
    public LibraryData ApplyUploadedAvatarUpdate(AvatarInput input)
    {
        var avatarId = input.AvatarId?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(avatarId)) throw new InvalidOperationException("Avatar not found.");
        lock (_gate)
        {
            var lib = Load();
            var now = DateTimeOffset.UtcNow;
            var avatar = lib.Avatars.FirstOrDefault(x => x.GroupId.Equals(UploadedAvatarGroupId, StringComparison.OrdinalIgnoreCase) && x.AvatarId.Equals(avatarId, StringComparison.OrdinalIgnoreCase));
            if (avatar is null)
            {
                var group = lib.Groups.FirstOrDefault(x => x.Id.Equals(UploadedAvatarGroupId, StringComparison.OrdinalIgnoreCase));
                if (group is null)
                {
                    group = new AvatarGroup
                    {
                        Id = UploadedAvatarGroupId,
                        Name = UploadedAvatarGroupName,
                        Description = "Synced from your VRChat uploaded avatars.",
                        SyncSource = VrChatUploadedAvatarsSyncSource,
                        Order = 0,
                        ReorderLocked = true,
                        CreatedAt = now,
                        UpdatedAt = now
                    };
                    lib.Groups.Add(group);
                }
                avatar = new AvatarFavorite
                {
                    Id = $"{UploadedAvatarGroupId}_{avatarId}",
                    GroupId = UploadedAvatarGroupId,
                    AvatarId = avatarId,
                    Order = NextAvatarOrder(lib, UploadedAvatarGroupId),
                    CreatedAt = now,
                    Source = "vrchat-uploaded"
                };
                lib.Avatars.Add(avatar);
            }
            FillAvatar(avatar, new AvatarInput
            {
                GroupId = avatar.GroupId,
                AvatarId = avatarId,
                Name = input.Name,
                Description = input.Description,
                AuthorId = input.AuthorId,
                AuthorName = input.AuthorName,
                ImageUrl = input.ImageUrl,
                ThumbnailImageUrl = input.ThumbnailImageUrl,
                ImageOverridePath = avatar.ImageOverridePath,
                ReleaseStatus = input.ReleaseStatus,
                Version = input.Version,
                Platforms = input.Platforms,
                Tags = input.Tags,
                SourceUrl = input.SourceUrl,
                Notes = avatar.Notes,
                RawJson = input.RawJson,
                Source = "vrchat-uploaded",
                RemoteCreatedAt = input.RemoteCreatedAt,
                RemoteUpdatedAt = input.RemoteUpdatedAt,
                RemoteFavoriteId = input.RemoteFavoriteId
            }, now);
            Save(lib);
            return lib;
        }
    }
    public LibraryData RemoveUploadedAvatar(string id)
    {
        var avatarId = id?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(avatarId)) throw new InvalidOperationException("Avatar not found.");
        lock (_gate)
        {
            var lib = Load();
            lib.Avatars.RemoveAll(x => x.GroupId.Equals(UploadedAvatarGroupId, StringComparison.OrdinalIgnoreCase) && x.AvatarId.Equals(avatarId, StringComparison.OrdinalIgnoreCase));
            Save(lib);
            return lib;
        }
    }
    public AvatarImageChangeResult ReplaceAvatarImage(string id)
    {
        var sourcePath = PickAvatarImageFile();
        if (string.IsNullOrWhiteSpace(sourcePath)) return new(true, null);
        lock (_gate)
        {
            var lib = Load();
            var avatar = lib.Avatars.FirstOrDefault(item => item.Id == id) ?? throw new InvalidOperationException("Avatar not found.");
            var extension = Path.GetExtension(sourcePath).ToLowerInvariant();
            if (!AvatarImageExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase)) throw new InvalidOperationException("Choose a PNG, JPG, JPEG, GIF, BMP, or WEBP image.");
            Directory.CreateDirectory(AppPaths.AvatarImageDirectory);
            var destinationPath = Path.Combine(AppPaths.AvatarImageDirectory, $"{SafeFileNameOrDefault(avatar.Id, "avatar")}{extension}");
            var temporaryPath = Path.Combine(AppPaths.AvatarImageDirectory, $".{Guid.NewGuid():N}{extension}");
            File.Copy(sourcePath, temporaryPath, true);
            File.Move(temporaryPath, destinationPath, true);
            var oldPath = avatar.ImageOverridePath;
            avatar.ImageOverridePath = destinationPath;
            avatar.UpdatedAt = DateTimeOffset.UtcNow;
            Save(lib);
            if (!destinationPath.Equals(oldPath, StringComparison.OrdinalIgnoreCase) && !lib.Avatars.Any(item => item.Id != avatar.Id && item.ImageOverridePath.Equals(oldPath, StringComparison.OrdinalIgnoreCase))) DeleteAvatarImageFile(oldPath);
            return new(false, lib);
        }
    }
    public LibraryData RestoreAvatarImage(string id)
    {
        lock (_gate)
        {
            var lib = Load();
            var avatar = lib.Avatars.FirstOrDefault(item => item.Id == id) ?? throw new InvalidOperationException("Avatar not found.");
            var oldPath = avatar.ImageOverridePath;
            avatar.ImageOverridePath = "";
            avatar.UpdatedAt = DateTimeOffset.UtcNow;
            Save(lib);
            if (!lib.Avatars.Any(item => item.ImageOverridePath.Equals(oldPath, StringComparison.OrdinalIgnoreCase))) DeleteAvatarImageFile(oldPath);
            return lib;
        }
    }
    public LibraryData ReorderAvatar(ReorderInput input)
    {
        lock (_gate)
        {
            var lib = Load();
            var avatar = lib.Avatars.FirstOrDefault(x => x.Id == input.Id) ?? throw new InvalidOperationException("Avatar not found.");
            var groupId = string.IsNullOrWhiteSpace(input.GroupId) ? avatar.GroupId : input.GroupId;
            if (IsPinnedSystemGroupId(groupId)) throw new InvalidOperationException("Unfavorited, Recent, and Deleted groups are managed automatically.");
            var avatars = lib.Avatars.Where(x => x.GroupId == groupId).OrderBy(x => x.Order).ThenBy(x => x.CreatedAt).ToList();
            if (!avatars.Remove(avatar)) throw new InvalidOperationException("Avatar is not in that group.");
            avatars.Insert(Math.Clamp(input.Position - 1, 0, avatars.Count), avatar);
            var now = DateTimeOffset.UtcNow;
            for (var i = 0; i < avatars.Count; i++)
            {
                avatars[i].Order = i;
                avatars[i].UpdatedAt = now;
            }
            Save(lib);
            return lib;
        }
    }
    public LibraryData ReorderAvatars(AvatarOrderInput input)
    {
        lock (_gate)
        {
            var lib = Load();
            if (string.IsNullOrWhiteSpace(input.GroupId)) throw new InvalidOperationException("Group not found.");
            var group = lib.Groups.FirstOrDefault(x => x.Id.Equals(input.GroupId, StringComparison.OrdinalIgnoreCase)) ?? throw new InvalidOperationException("Group not found.");
            if (IsPinnedSystemGroupId(group.Id)) throw new InvalidOperationException("Unfavorited, Recent, and Deleted groups are managed automatically.");
            if (IsSyncedGroupId(group.Id)) throw new InvalidOperationException("Use synced edit mode to reorder synced groups.");
            var current = lib.Avatars
                .Where(x => x.GroupId.Equals(group.Id, StringComparison.OrdinalIgnoreCase))
                .OrderBy(x => x.Order)
                .ThenBy(x => x.CreatedAt)
                .ToList();
            var byId = current.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
            var orderedIds = (input.AvatarIds ?? [])
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (orderedIds.Count != current.Count || orderedIds.Any(id => !byId.ContainsKey(id)))
            {
                throw new InvalidOperationException("Avatar order did not match the current group.");
            }

            var now = DateTimeOffset.UtcNow;
            for (var i = 0; i < orderedIds.Count; i++)
            {
                var avatar = byId[orderedIds[i]];
                avatar.Order = i;
                avatar.UpdatedAt = now;
            }
            Save(lib);
            return lib;
        }
    }
    public LibraryData MoveAvatar(MoveAvatarInput input)
    {
        lock (_gate)
        {
            var lib = Load();
            var avatar = lib.Avatars.FirstOrDefault(x => x.Id == input.AvatarId) ?? throw new InvalidOperationException("Avatar not found.");
            if (lib.Groups.All(x => x.Id != input.GroupId)) throw new InvalidOperationException("Choose a valid group.");
            if (IsPinnedSystemGroupId(input.GroupId)) throw new InvalidOperationException("Unfavorited, Recent, and Deleted groups are managed automatically.");
            if (AvatarExistsInGroup(lib, input.GroupId, avatar.AvatarId, avatar.Id)) throw new InvalidOperationException("That avatar is already in the group.");
            EnsureSyncedGroupCapacity(lib, input.GroupId, avatar.Id, avatar.AvatarId);
            PlaceAvatarAtTop(lib, avatar, input.GroupId);
            avatar.UpdatedAt = DateTimeOffset.UtcNow;
            Save(lib);
            return lib;
        }
    }
    public LibraryData CopyAvatar(MoveAvatarInput input)
    {
        lock (_gate)
        {
            var lib = Load();
            var avatar = lib.Avatars.FirstOrDefault(x => x.Id == input.AvatarId) ?? throw new InvalidOperationException("Avatar not found.");
            if (lib.Groups.All(x => x.Id != input.GroupId)) throw new InvalidOperationException("Choose a valid group.");
            if (IsPinnedSystemGroupId(input.GroupId)) throw new InvalidOperationException("Unfavorited, Recent, and Deleted groups are managed automatically.");
            if (AvatarExistsInGroup(lib, input.GroupId, avatar.AvatarId, avatar.Id)) throw new InvalidOperationException("That avatar is already in the group.");
            EnsureSyncedGroupCapacity(lib, input.GroupId, "", avatar.AvatarId);
            var now = DateTimeOffset.UtcNow;
            ShiftAvatarOrdersDown(lib, input.GroupId);
            lib.Avatars.Add(CloneAvatar(avatar, input.GroupId, now, 0));
            Save(lib);
            return lib;
        }
    }
    public CopyAvatarsResult CopyAvatars(CopyAvatarsInput input)
    {
        lock (_gate)
        {
            var lib = Load();
            if (lib.Groups.All(x => !x.Id.Equals(input.GroupId, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Choose a valid group.");
            if (IsPinnedSystemGroupId(input.GroupId))
                throw new InvalidOperationException("Unfavorited, Recent, and Deleted groups are managed automatically.");

            var sourceIds = (input.AvatarIds ?? [])
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var byId = lib.Avatars.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
            var candidates = new List<AvatarFavorite>();
            var skippedLocalIds = new List<string>();
            var seenTargetIdentity = lib.Avatars
                .Where(x => x.GroupId.Equals(input.GroupId, StringComparison.OrdinalIgnoreCase))
                .Select(AvatarCopyIdentity)
                .Where(x => x.Length > 0)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var sourceId in sourceIds)
            {
                if (!byId.TryGetValue(sourceId, out var source)
                    || source.GroupId.Equals(input.GroupId, StringComparison.OrdinalIgnoreCase)
                    || !seenTargetIdentity.Add(AvatarCopyIdentity(source)))
                {
                    skippedLocalIds.Add(sourceId);
                    continue;
                }
                candidates.Add(source);
            }

            var targetCount = lib.Avatars.Count(x => x.GroupId.Equals(input.GroupId, StringComparison.OrdinalIgnoreCase));
            if (IsSyncedFavoriteGroupId(input.GroupId) && targetCount + candidates.Count > SyncedGroupAvatarLimit)
                throw new InvalidOperationException($"Synced VRChat favorite groups can only contain {SyncedGroupAvatarLimit} avatars.");

            var now = DateTimeOffset.UtcNow;
            foreach (var avatar in lib.Avatars.Where(x => x.GroupId.Equals(input.GroupId, StringComparison.OrdinalIgnoreCase)))
                avatar.Order += candidates.Count;
            var copiedLocalIds = new List<string>(candidates.Count);
            for (var i = 0; i < candidates.Count; i++)
            {
                var copy = CloneAvatar(candidates[i], input.GroupId, now, i);
                lib.Avatars.Add(copy);
                copiedLocalIds.Add(copy.Id);
            }
            if (copiedLocalIds.Count > 0) Save(lib);
            return new CopyAvatarsResult(lib, copiedLocalIds, skippedLocalIds);
        }
    }
    public ExportResult BackupGroup(string id)
    {
        lock (_gate)
        {
            var lib = Load();
            var group = lib.Groups.FirstOrDefault(x => x.Id == id) ?? throw new InvalidOperationException("Group not found.");
            return WriteGroupBackup(lib, group, "edit");
        }
    }
    public async Task<AccountBackupResult> CreateAccountBackupAsync(VrChatClient client, string reason = "manual")
    {
        LibraryData lib;
        lock (_gate)
        {
            lib = Load();
        }
        var social = await CaptureAccountBackupSocialDataAsync(client);
        lock (_gate)
        {
            var result = WriteAccountBackup(lib, reason, social);
            PruneAccountBackups();
            return result;
        }
    }
    public AccountBackupResult CreateAccountBackup(string reason = "manual")
    {
        lock (_gate)
        {
            var result = WriteAccountBackup(Load(), reason);
            PruneAccountBackups();
            return result;
        }
    }
    public AccountBackupListResult ListAccountBackups()
    {
        Directory.CreateDirectory(_accountBackupDirectory);
        PruneAccountBackups();
        var files = AccountBackupFiles()
            .Select(AccountBackupFileInfo)
            .OrderByDescending(x => x.LastModified)
            .ToList();
        return new AccountBackupListResult(_accountBackupDirectory, AccountBackupRetention, files);
    }
    public BackupListResult ListGroupBackups()
    {
        Directory.CreateDirectory(_backupDirectory);
        PruneGroupBackups();
        var files = GroupBackupFiles()
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .ThenByDescending(file => file.Name, StringComparer.OrdinalIgnoreCase)
            .Select(file => new BackupFileInfo(file.Name, file.DisplayName, file.Path, file.Size, file.LastWriteTimeUtc.ToLocalTime(), GroupBackupReasonDisplay(file.Name), file.GroupId, file.BackupType))
            .ToList();
        return new BackupListResult(_backupDirectory, files);
    }
    public LibraryData RestoreBackup(BackupRestoreInput input)
    {
        lock (_gate)
        {
            var backupPath = ResolveBackupPath(input.Path);
            var summary = JsonSerializer.Deserialize<GroupFileSummary>(File.ReadAllText(backupPath), ProgramJson.Options)
                ?? throw new InvalidOperationException("Backup file is not a valid group backup.");
            if (string.IsNullOrWhiteSpace(summary.Name)) throw new InvalidOperationException("Backup file is missing a group name.");

            var lib = Load();
            var now = DateTimeOffset.UtcNow;
            var replace = input.Mode.Equals("replace", StringComparison.OrdinalIgnoreCase);
            var groupId = replace && !string.IsNullOrWhiteSpace(summary.Id) ? summary.Id : NewId("grp");
            var group = lib.Groups.FirstOrDefault(x => x.Id.Equals(groupId, StringComparison.OrdinalIgnoreCase));

            if (replace)
            {
                if (group is null)
                {
                    group = new AvatarGroup { Id = groupId, CreatedAt = now, Order = NextGroupOrder(lib) };
                    lib.Groups.Add(group);
                }
                lib.Avatars.RemoveAll(x => x.GroupId.Equals(groupId, StringComparison.OrdinalIgnoreCase));
                group.Name = summary.Name.Trim();
            }
            else
            {
                group = new AvatarGroup { Id = groupId, CreatedAt = now, Order = NextGroupOrder(lib) };
                group.Name = UniqueGroupName(lib, summary.Name);
                lib.Groups.Add(group);
            }

            group.Description = summary.Description ?? "";
            group.Icon = CleanGroupIcon(summary.Icon);
            group.BackgroundEffect = CleanBackgroundEffect(summary.BackgroundEffect);
            group.BackgroundFolder = "";
            group.ReorderLocked = IsDefaultReorderLockedGroupId(group.Id) ? true : group.ReorderLocked;
            group.UpdatedAt = now;

            var order = 0;
            foreach (var avatar in summary.Avatars ?? [])
            {
                avatar.GroupId = group.Id;
                lib.Avatars.Add(CloneAvatar(avatar, group.Id, now, order++));
            }

            if (BackgroundStore.RestoreGroupBackground(backupPath, group.Id, group.Name))
            {
                group.BackgroundFolder = RelativeGroupBackgroundFolder(group.Id, group.Name);
            }
            else if (replace)
            {
                BackgroundStore.DeleteGroupBackground(group.Id, group.Name);
            }

            NormalizeOrders(lib);
            Save(lib);
            return lib;
        }
    }
    public async Task<SyncedAvatarOrderApplyResult> ApplySyncedGroupAvatarOrderAsync(SyncedAvatarOrderInput input, VrChatClient client, Action<SyncedAvatarOrderProgress>? progress = null)
    {
        List<string> avatarIds;
        string backupPath;
        lock (_gate)
        {
            var lib = Load();
            var group = lib.Groups.FirstOrDefault(x => x.Id.Equals(input.GroupId, StringComparison.OrdinalIgnoreCase)) ?? throw new InvalidOperationException("Group not found.");
            if (!IsSyncedFavoriteGroupId(group.Id)) throw new InvalidOperationException("Only synced VRChat favorite groups can be applied to VRChat.");
            avatarIds = OrderedSyncedAvatarIds(lib, group.Id, input.AvatarIds ?? []);
            progress?.Invoke(new SyncedAvatarOrderProgress(group.Id, "backup", "Creating backup...", 0, avatarIds.Count));
            backupPath = WriteGroupBackup(lib, group, "pre-save").Path;
        }

        VrChatFavoriteRecompileResult remoteResult;
        try
        {
            remoteResult = await client.RecompileFavoriteAvatarGroupAsync(input.GroupId, avatarIds, progress);
        }
        catch
        {
            progress?.Invoke(new SyncedAvatarOrderProgress(input.GroupId, "failed", "Refavoriting failed.", 0, avatarIds.Count));
            throw;
        }

        lock (_gate)
        {
            var lib = Load();
            var group = lib.Groups.FirstOrDefault(x => x.Id.Equals(input.GroupId, StringComparison.OrdinalIgnoreCase)) ?? throw new InvalidOperationException("Group not found.");
            var orderByLocalId = (input.AvatarIds ?? []).Select((id, index) => new { id, index })
                .GroupBy(x => x.id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(x => x.Key, x => x.First().index, StringComparer.OrdinalIgnoreCase);
            var now = DateTimeOffset.UtcNow;
            foreach (var avatar in lib.Avatars.Where(x => x.GroupId.Equals(group.Id, StringComparison.OrdinalIgnoreCase)))
            {
                if (orderByLocalId.TryGetValue(avatar.Id, out var order))
                {
                    avatar.Order = order;
                    avatar.UpdatedAt = now;
                }
            }
            Save(lib);
            progress?.Invoke(new SyncedAvatarOrderProgress(group.Id, "complete", "Refavoriting finished.", remoteResult.Added, remoteResult.Added));
            return new SyncedAvatarOrderApplyResult(lib, remoteResult.Removed, remoteResult.Added, remoteResult.Tag, backupPath);
        }
    }
    public async Task<GroupClearResult> ClearGroupAvatarsAsync(string groupId, VrChatClient client)
    {
        var synced = IsSyncedFavoriteGroupId(groupId);
        string backupPath;
        int localCount;
        lock (_gate)
        {
            var lib = Load();
            var group = lib.Groups.FirstOrDefault(x => x.Id.Equals(groupId, StringComparison.OrdinalIgnoreCase)) ?? throw new InvalidOperationException("Group not found.");
            localCount = lib.Avatars.Count(x => x.GroupId.Equals(group.Id, StringComparison.OrdinalIgnoreCase));
            if (localCount == 0) return new GroupClearResult(lib, 0, "");
            backupPath = WriteGroupBackup(lib, group, "unfavorited").Path;
        }

        VrChatFavoriteRecompileResult? remoteResult = null;
        if (synced)
        {
            remoteResult = await client.RecompileFavoriteAvatarGroupAsync(groupId, []);
        }

        lock (_gate)
        {
            var lib = Load();
            var group = lib.Groups.FirstOrDefault(x => x.Id.Equals(groupId, StringComparison.OrdinalIgnoreCase)) ?? throw new InvalidOperationException("Group not found.");
            var removed = lib.Avatars.RemoveAll(x => x.GroupId.Equals(group.Id, StringComparison.OrdinalIgnoreCase));
            group.UpdatedAt = DateTimeOffset.UtcNow;
            Save(lib);
            return new GroupClearResult(lib, synced ? remoteResult?.Removed ?? removed : removed, backupPath);
        }
    }
    public LibraryData Import(JsonElement payload)
    {
        lock (_gate)
        {
            var imported = ReadImport(payload);
            if (imported.Groups.Count == 0) throw new InvalidOperationException("Import JSON does not contain any groups.");
            var lib = Load();
            var now = DateTimeOffset.UtcNow;
            var groupMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var incoming in imported.Groups.OrderBy(x => x.Order).ThenBy(x => x.CreatedAt))
            {
                var newId = NewId("grp");
                var group = new AvatarGroup { Id = newId, Name = UniqueGroupName(lib, incoming.Name), Description = incoming.Description ?? "", Icon = CleanGroupIcon(incoming.Icon), BackgroundFolder = "", BackgroundEffect = CleanBackgroundEffect(incoming.BackgroundEffect), Order = NextGroupOrder(lib), CreatedAt = now, UpdatedAt = now };
                if (BackgroundStore.CopyImportedGroupBackground(incoming.BackgroundFolder, newId, group.Name)) group.BackgroundFolder = RelativeGroupBackgroundFolder(newId, group.Name);
                lib.Groups.Add(group);
                if (!string.IsNullOrWhiteSpace(incoming.Id)) groupMap[incoming.Id] = newId;
            }

            foreach (var avatar in imported.Avatars.OrderBy(x => x.Order).ThenBy(x => x.CreatedAt))
            {
                var targetGroupId = !string.IsNullOrWhiteSpace(avatar.GroupId) && groupMap.TryGetValue(avatar.GroupId, out var mapped)
                    ? mapped
                    : imported.Groups.Count == 1
                        ? groupMap.Values.First()
                        : "";
                if (string.IsNullOrWhiteSpace(targetGroupId))
                {
                    continue;
                }
                lib.Avatars.Add(CloneAvatar(avatar, targetGroupId, now, NextAvatarOrder(lib, targetGroupId)));
            }
            Save(lib);
            return lib;
        }
    }
    public ExportResult ExportToFile()
    {
        lock (_gate)
        {
            Directory.CreateDirectory(_exportDirectory);
            var path = Path.Combine(_exportDirectory, $"vrcneph-export-{DateTimeOffset.Now:yyyyMMdd-HHmmss}.json");
            File.WriteAllText(path, JsonSerializer.Serialize(CleanExport(Load()), ProgramJson.Options));
            return new ExportResult(path);
        }
    }
    public ExportResult ExportGroup(string id)
    {
        lock (_gate)
        {
            var lib = Load();
            var group = lib.Groups.FirstOrDefault(x => x.Id == id) ?? throw new InvalidOperationException("Group not found.");
            var summary = GroupSummary(group, lib.Avatars.Where(x => x.GroupId == id).OrderBy(x => x.Order));
            Directory.CreateDirectory(_exportDirectory);
            var path = UniqueBackupPath(_exportDirectory, $"{SafeFileNameOrDefault(group.Name, "Group")}.json");
            File.WriteAllText(path, JsonSerializer.Serialize(summary, ProgramJson.Options));
            return new ExportResult(path);
        }
    }
    public async Task<VrChatSyncResult> SyncVrChatFavoritesAsync(VrChatClient client)
    {
        var imported = await client.GetFavoriteAvatarsAsync();
        var uploadedAvatars = await TryGetUploadedAvatarsAsync(client);
        var storedAvatarRefresh = await RefreshStoredFavoriteAvatarsAsync(client);
        var socialBackup = await CaptureAccountBackupSocialDataAsync(client);
        lock (_gate)
        {
            var lib = Load();
            var previousSyncedRows = lib.Avatars
                .Where(x => x.GroupId.StartsWith("vrc_", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(x.AvatarId))
                .ToList();
            var previousSynced = previousSyncedRows
                .Where(x => x.GroupId.StartsWith("vrc_", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(x.AvatarId))
                .GroupBy(x => x.AvatarId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(x => x.Key, x => x.OrderByDescending(a => a.UpdatedAt).First(), StringComparer.OrdinalIgnoreCase);
            var previousSyncedByLocation = previousSyncedRows
                .GroupBy(x => SyncedAvatarKey(x.GroupId, x.AvatarId), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(x => x.Key, x => x.OrderBy(a => a.Order).ThenBy(a => a.CreatedAt).First(), StringComparer.OrdinalIgnoreCase);
            var previousSyncedGroups = lib.Groups
                .Where(x => x.Id.StartsWith("vrc_", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
            var previousDeleted = lib.Avatars
                .Where(x => x.GroupId.Equals(DeletedAvatarGroupId, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(x.AvatarId))
                .GroupBy(x => x.AvatarId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(x => x.Key, x => x.OrderByDescending(a => a.UpdatedAt).First(), StringComparer.OrdinalIgnoreCase);
            var activeAvatarIds = imported.Avatars
                .Select(x => x.Avatar.AvatarId)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            lib.Groups.RemoveAll(x => x.Id.StartsWith("vrc_", StringComparison.OrdinalIgnoreCase));
            lib.Avatars.RemoveAll(x => x.GroupId.StartsWith("vrc_", StringComparison.OrdinalIgnoreCase));
            lib.Groups.RemoveAll(x => x.Id.Equals(UpdatedAvatarGroupId, StringComparison.OrdinalIgnoreCase));
            lib.Avatars.RemoveAll(x => x.GroupId.Equals(UpdatedAvatarGroupId, StringComparison.OrdinalIgnoreCase));
            if (uploadedAvatars is not null)
            {
                lib.Groups.RemoveAll(x => x.Id.Equals(UploadedAvatarGroupId, StringComparison.OrdinalIgnoreCase));
                lib.Avatars.RemoveAll(x => x.GroupId.Equals(UploadedAvatarGroupId, StringComparison.OrdinalIgnoreCase));
            }
            var now = DateTimeOffset.UtcNow;
            var newSyncedGroupOrder = lib.Groups.Count == 0 ? 0 : lib.Groups.Min(x => x.Order) - imported.Groups.Count;
            var newSyncedGroupIndex = 0;
            foreach (var group in imported.Groups.OrderBy(x => x.SortOrder))
            {
                var groupId = $"vrc_{group.Tag}";
                var avatars = imported.Avatars.Where(x => x.GroupTag == group.Tag).Select(x => x.Avatar).Take(SyncedGroupAvatarLimit).ToList();
                previousSyncedGroups.TryGetValue(groupId, out var previousGroup);
                lib.Groups.Add(new AvatarGroup
                {
                    Id = groupId,
                    Name = group.DisplayName,
                    Description = $"Synced from VRChat favorite group {group.Tag}. {avatars.Count} avatars. Last synced {DateTimeOffset.Now:g}.",
                    SyncSource = VrChatFavoritesSyncSource,
                    Order = previousGroup?.Order ?? newSyncedGroupOrder + newSyncedGroupIndex++,
                    ReorderLocked = previousGroup?.ReorderLocked ?? true,
                    CreatedAt = previousGroup?.CreatedAt ?? now,
                    UpdatedAt = now
                });

                var syncedAvatars = avatars
                    .Where(x => !string.IsNullOrWhiteSpace(x.AvatarId))
                    .Select(avatar =>
                    {
                        previousSyncedByLocation.TryGetValue(SyncedAvatarKey(groupId, avatar.AvatarId), out var previous);
                        return new SyncedAvatarSyncItem(avatar, previous);
                    })
                    .ToList();
                for (var order = 0; order < syncedAvatars.Count; order++)
                {
                    var item = syncedAvatars[order];
                    lib.Avatars.Add(CreateSyncedFavorite(item.Avatar, item.Previous, groupId, now, order));
                }
            }
            ApplyStoredAvatarDetailRefreshes(lib, storedAvatarRefresh.UpdatedAvatars, now);
            var movedToDeleted = ArchiveDeletedVrChatAvatars(lib, imported.DeletedAvatars, previousSynced, previousDeleted, activeAvatarIds, now);
            movedToDeleted.AddRange(ArchiveUnavailableStoredFavoriteAvatars(lib, storedAvatarRefresh.UnavailableAvatars, previousDeleted, now));
            var unavailableAvatarIds = imported.DeletedAvatars
                .Select(x => x.Avatar.AvatarId)
                .Concat(storedAvatarRefresh.UnavailableAvatars.Select(x => x.AvatarId))
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            ArchiveExternallyUnfavoritedAvatars(lib, previousSynced, activeAvatarIds, unavailableAvatarIds, now);
            if (uploadedAvatars is not null) AddUploadedAvatarGroup(lib, uploadedAvatars, now);
            NormalizeOrders(lib);
            Save(lib, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { UploadedAvatarGroupId, UpdatedAvatarGroupId });
            AddUpdatedAvatarGroup(lib, storedAvatarRefresh.ChangedAvatars, now);
            NormalizeOrders(lib);
            _ = WriteAccountBackup(lib, "sync", socialBackup);
            PruneAccountBackups();
            var uploadedCount = uploadedAvatars?.Count ?? lib.Avatars.Count(x => x.GroupId.Equals(UploadedAvatarGroupId, StringComparison.OrdinalIgnoreCase));
            return new VrChatSyncResult(lib, imported.Groups.Count, imported.Avatars.Count, movedToDeleted.Count, movedToDeleted.Select(x => x.Name).ToList(), movedToDeleted, storedAvatarRefresh.ChangedAvatars.Count, storedAvatarRefresh.ChangedAvatars.Select(x => string.IsNullOrWhiteSpace(x.Name) ? x.AvatarId : x.Name).Where(x => !string.IsNullOrWhiteSpace(x)).ToList(), uploadedCount, imported.FavoriteGroupLimit, 0, []);
        }
    }
    private static async Task<AccountBackupSocialData> CaptureAccountBackupSocialDataAsync(VrChatClient client)
    {
        var friends = await TryBackupFetchAsync(async () => (await client.GetFriendsAsync(new PageInput(100, 0))).Friends);
        var favoriteFriends = await ReadAllFavoriteFriendsForBackupAsync(client);
        var favoriteWorlds = await TryBackupFetchAsync(async () => (await client.GetFavoriteWorldsAsync(new PageInput(100, 0))).Worlds);
        var favoriteWorldGroups = await TryBackupFetchAsync(async () => (await client.GetFavoriteWorldGroupsAsync(new PageInput(100, 0))).Groups);
        var uploadedWorlds = await TryBackupFetchAsync(async () => (await client.GetUserWorldsAsync("me")).Worlds);
        return new AccountBackupSocialData(friends, favoriteFriends, favoriteWorlds, favoriteWorldGroups, uploadedWorlds);
    }
    private static async Task<List<VrChatFriendSummary>> ReadAllFavoriteFriendsForBackupAsync(VrChatClient client)
    {
        var all = new List<VrChatFriendSummary>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var offset = 0;
        while (true)
        {
            VrChatFriendListResult page;
            try { page = await client.GetFavoriteFriendsAsync(new PageInput(100, offset)); }
            catch { break; }
            if (page.Friends.Count == 0) break;
            foreach (var friend in page.Friends)
            {
                if (!string.IsNullOrWhiteSpace(friend.Id) && seen.Add(friend.Id)) all.Add(friend);
            }
            if (!page.HasMore) break;
            offset += page.Friends.Count;
        }
        return all;
    }
    private static async Task<List<T>> TryBackupFetchAsync<T>(Func<Task<List<T>>> fetch)
    {
        try { return await fetch(); }
        catch { return []; }
    }
    private async Task<StoredAvatarRefreshResult> RefreshStoredFavoriteAvatarsAsync(VrChatClient client)
    {
        List<AvatarInput> candidates;
        lock (_gate)
        {
            var lib = Load();
            candidates = lib.Avatars
                .Where(x => !string.IsNullOrWhiteSpace(x.AvatarId)
                    && !x.GroupId.Equals(DeletedAvatarGroupId, StringComparison.OrdinalIgnoreCase)
                    && !x.GroupId.Equals(RecentAvatarGroupId, StringComparison.OrdinalIgnoreCase)
                    && !x.GroupId.Equals(UploadedAvatarGroupId, StringComparison.OrdinalIgnoreCase)
                    && !x.GroupId.Equals(UpdatedAvatarGroupId, StringComparison.OrdinalIgnoreCase))
                .GroupBy(x => x.AvatarId, StringComparer.OrdinalIgnoreCase)
                .Select(x => AvatarInputFromFavorite(x.OrderByDescending(a => a.UpdatedAt).First()))
                .ToList();
        }

        if (candidates.Count == 0) return new StoredAvatarRefreshResult([], [], []);

        var updated = new List<AvatarInput>();
        var changed = new List<AvatarInput>();
        var unavailable = new List<AvatarInput>();
        using var gate = new SemaphoreSlim(8, 8);
        var tasks = candidates.Select(async candidate =>
        {
            await gate.WaitAsync();
            try
            {
                var live = await client.FetchAvatarAsync(candidate.AvatarId);
                if (IsStoredUnavailableReleaseStatus(live.ReleaseStatus))
                {
                    MergeUnavailableStoredDetails(candidate, live);
                    _appData.RecordAvatarMetadataChange(candidate, live, "unavailable");
                    lock (unavailable) unavailable.Add(candidate);
                    return;
                }

                lock (updated) updated.Add(live);
                if (AvatarMetadataChanged(candidate, live))
                {
                    _appData.RecordAvatarMetadataChange(candidate, live, "metadata_changed");
                    lock (changed) changed.Add(live);
                }
            }
            catch
            {
            }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks);
        var uniqueChanged = changed
            .Where(x => !string.IsNullOrWhiteSpace(x.AvatarId))
            .GroupBy(x => x.AvatarId, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.First())
            .ToList();
        return new StoredAvatarRefreshResult(updated, unavailable, uniqueChanged);
    }
    private static async Task<List<AvatarInput>?> TryGetUploadedAvatarsAsync(VrChatClient client)
    {
        try
        {
            return await client.GetUploadedAvatarsAsync();
        }
        catch
        {
            return null;
        }
    }
    private sealed record StoredAvatarRefreshResult(List<AvatarInput> UpdatedAvatars, List<AvatarInput> UnavailableAvatars, List<AvatarInput> ChangedAvatars);
    private static AvatarInput AvatarInputFromFavorite(AvatarFavorite favorite) => new()
    {
        Id = favorite.Id,
        GroupId = favorite.GroupId,
        AvatarId = favorite.AvatarId,
        Name = favorite.Name,
        Description = favorite.Description,
        AuthorId = favorite.AuthorId,
        AuthorName = favorite.AuthorName,
        ImageUrl = favorite.ImageUrl,
        ThumbnailImageUrl = favorite.ThumbnailImageUrl,
        ReleaseStatus = favorite.ReleaseStatus,
        Version = favorite.Version,
        Platforms = favorite.Platforms,
        Tags = favorite.Tags,
        SourceUrl = favorite.SourceUrl,
        Notes = favorite.Notes,
        RawJson = favorite.RawJson,
        Source = favorite.Source,
        RemoteCreatedAt = favorite.RemoteCreatedAt,
        RemoteUpdatedAt = favorite.RemoteUpdatedAt,
        RemoteFavoriteId = favorite.RemoteFavoriteId
    };
    private static void MergeUnavailableStoredDetails(AvatarInput stored, AvatarInput live)
    {
        stored.ReleaseStatus = ArchivedReleaseStatus(live.ReleaseStatus);
        if (!string.IsNullOrWhiteSpace(live.RawJson)) stored.RawJson = live.RawJson;
        if (!string.IsNullOrWhiteSpace(live.Source)) stored.Source = live.Source;
        if (!string.IsNullOrWhiteSpace(live.SourceUrl)) stored.SourceUrl = live.SourceUrl;
    }
    private static void ApplyStoredAvatarDetailRefreshes(LibraryData lib, List<AvatarInput> updates, DateTimeOffset now)
    {
        if (updates.Count == 0) return;
        var byAvatarId = updates
            .Where(x => !string.IsNullOrWhiteSpace(x.AvatarId) && !IsStoredUnavailableReleaseStatus(x.ReleaseStatus))
            .GroupBy(x => x.AvatarId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.Key, x => x.First(), StringComparer.OrdinalIgnoreCase);
        if (byAvatarId.Count == 0) return;

        foreach (var avatar in lib.Avatars)
        {
            if (string.IsNullOrWhiteSpace(avatar.AvatarId)
                || avatar.GroupId.Equals(DeletedAvatarGroupId, StringComparison.OrdinalIgnoreCase)
                || avatar.GroupId.Equals(RecentAvatarGroupId, StringComparison.OrdinalIgnoreCase)
                || !byAvatarId.TryGetValue(avatar.AvatarId, out var live))
            {
                continue;
            }

            RefreshAvatarMetadata(avatar, live, now);
        }
    }
    private static void AddUploadedAvatarGroup(LibraryData lib, List<AvatarInput> uploadedAvatars, DateTimeOffset now)
    {
        lib.Groups.Add(new AvatarGroup
        {
            Id = UploadedAvatarGroupId,
            Name = UploadedAvatarGroupName,
            Description = $"Synced from your VRChat uploaded avatars. {uploadedAvatars.Count} avatars. Last synced {DateTimeOffset.Now:g}.",
            SyncSource = VrChatUploadedAvatarsSyncSource,
            Order = 0,
            ReorderLocked = true,
            CreatedAt = now,
            UpdatedAt = now
        });

        var order = 0;
        foreach (var avatar in uploadedAvatars
            .Where(x => !string.IsNullOrWhiteSpace(x.AvatarId))
            .GroupBy(x => x.AvatarId, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.First()))
        {
            avatar.Source = "vrchat-uploaded";
            var favorite = CloneAvatar(avatar, UploadedAvatarGroupId, now, order++);
            favorite.Id = $"{UploadedAvatarGroupId}_{favorite.AvatarId}";
            lib.Avatars.Add(favorite);
        }
    }
    private static void AddUpdatedAvatarGroup(LibraryData lib, List<AvatarInput> changedAvatars, DateTimeOffset now)
    {
        if (changedAvatars.Count == 0) return;
        lib.Groups.Add(new AvatarGroup
        {
            Id = UpdatedAvatarGroupId,
            Name = UpdatedAvatarGroupName,
            Description = "Avatars whose VRChat metadata changed during this sync. This temporary group clears on restart.",
            Order = 0,
            ReorderLocked = true,
            CreatedAt = now,
            UpdatedAt = now
        });

        var order = 0;
        foreach (var avatar in changedAvatars
            .Where(x => !string.IsNullOrWhiteSpace(x.AvatarId))
            .GroupBy(x => x.AvatarId, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.First()))
        {
            avatar.Source = "vrchat-updated";
            var favorite = CloneAvatar(avatar, UpdatedAvatarGroupId, now, order++);
            favorite.Id = $"{UpdatedAvatarGroupId}_{favorite.AvatarId}";
            lib.Avatars.Add(favorite);
        }
    }
    private static void RefreshAvatarMetadata(AvatarFavorite avatar, AvatarInput live, DateTimeOffset now)
    {
        if (!string.IsNullOrWhiteSpace(live.Name)) avatar.Name = live.Name.Trim();
        avatar.Description = live.Description?.Trim() ?? avatar.Description;
        avatar.AuthorId = live.AuthorId?.Trim() ?? avatar.AuthorId;
        avatar.AuthorName = live.AuthorName?.Trim() ?? avatar.AuthorName;
        avatar.ImageUrl = live.ImageUrl?.Trim() ?? avatar.ImageUrl;
        avatar.ThumbnailImageUrl = live.ThumbnailImageUrl?.Trim() ?? avatar.ThumbnailImageUrl;
        avatar.ReleaseStatus = live.ReleaseStatus?.Trim() ?? avatar.ReleaseStatus;
        avatar.Version = live.Version?.Trim() ?? avatar.Version;
        avatar.Platforms = live.Platforms?.Trim() ?? avatar.Platforms;
        avatar.Tags = live.Tags?.Trim() ?? avatar.Tags;
        avatar.SourceUrl = live.SourceUrl?.Trim() ?? avatar.SourceUrl;
        avatar.RawJson = live.RawJson?.Trim() ?? avatar.RawJson;
        if (!string.IsNullOrWhiteSpace(live.Source)) avatar.Source = live.Source.Trim();
        if (!string.IsNullOrWhiteSpace(live.RemoteCreatedAt)) avatar.RemoteCreatedAt = live.RemoteCreatedAt.Trim();
        if (!string.IsNullOrWhiteSpace(live.RemoteUpdatedAt)) avatar.RemoteUpdatedAt = live.RemoteUpdatedAt.Trim();
        avatar.UpdatedAt = now;
    }
    private static bool AvatarMetadataChanged(AvatarInput stored, AvatarInput live)
    {
        if (IsStoredUnavailableReleaseStatus(live.ReleaseStatus)) return false;
        if (!HasVrChatMetadataBaseline(stored)) return false;
        return RemoteUpdatedAtMovedForward(stored.RemoteUpdatedAt, live.RemoteUpdatedAt);
    }
    private static bool HasVrChatMetadataBaseline(AvatarInput stored)
    {
        var source = stored.Source?.Trim() ?? "";
        return source.Contains("vrchat", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(stored.RemoteUpdatedAt);
    }
    private static bool RemoteUpdatedAtMovedForward(string? oldValue, string? newValue)
    {
        var oldText = oldValue?.Trim() ?? "";
        var newText = newValue?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(oldText) || string.IsNullOrWhiteSpace(newText)) return false;
        if (!DateTimeOffset.TryParse(oldText, out var oldDate) || !DateTimeOffset.TryParse(newText, out var newDate)) return false;
        return newDate > oldDate;
    }
    private static bool IsStoredUnavailableReleaseStatus(string? status)
    {
        var value = status?.Trim() ?? "";
        return value.Equals("hidden", StringComparison.OrdinalIgnoreCase)
            || value.Equals("private", StringComparison.OrdinalIgnoreCase)
            || value.Equals("deleted", StringComparison.OrdinalIgnoreCase)
            || value.Equals("unavailable", StringComparison.OrdinalIgnoreCase);
    }
    private static List<DeletedAvatarMoveSummary> ArchiveUnavailableStoredFavoriteAvatars(
        LibraryData lib,
        List<AvatarInput> unavailableAvatars,
        Dictionary<string, AvatarFavorite> previousDeleted,
        DateTimeOffset now)
    {
        var moved = new List<DeletedAvatarMoveSummary>();
        if (unavailableAvatars.Count == 0) return moved;

        var group = EnsureDeletedAvatarGroup(lib, now);
        var archivedIds = lib.Avatars
            .Where(x => x.GroupId.Equals(DeletedAvatarGroupId, StringComparison.OrdinalIgnoreCase))
            .Select(x => x.AvatarId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var incoming in unavailableAvatars)
        {
            var avatarId = incoming.AvatarId?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(avatarId)) continue;

            var previous = lib.Avatars
                .Where(x => x.AvatarId.Equals(avatarId, StringComparison.OrdinalIgnoreCase)
                    && !x.GroupId.Equals(DeletedAvatarGroupId, StringComparison.OrdinalIgnoreCase)
                    && !x.GroupId.Equals(RecentAvatarGroupId, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(x => x.UpdatedAt)
                .FirstOrDefault();
            lib.Avatars.RemoveAll(x => x.AvatarId.Equals(avatarId, StringComparison.OrdinalIgnoreCase)
                && !x.GroupId.Equals(DeletedAvatarGroupId, StringComparison.OrdinalIgnoreCase)
                && !x.GroupId.Equals(RecentAvatarGroupId, StringComparison.OrdinalIgnoreCase));

            if (archivedIds.Contains(avatarId)) continue;
            previousDeleted.TryGetValue(avatarId, out var oldDeleted);
            var archive = CreateDeletedArchiveAvatar(incoming, previous ?? oldDeleted, group.Id, now, NextAvatarOrder(lib, group.Id));
            lib.Avatars.Add(archive);
            archivedIds.Add(avatarId);
            moved.Add(new DeletedAvatarMoveSummary(archive.Name, archive.ReleaseStatus));
        }
        return moved;
    }
    private sealed record SyncedAvatarSyncItem(AvatarInput Avatar, AvatarFavorite? Previous);
    private static AvatarFavorite CreateSyncedFavorite(AvatarInput incoming, AvatarFavorite? previous, string groupId, DateTimeOffset now, int order)
    {
        incoming.GroupId = groupId;
        incoming.Source = "vrchat";
        var favorite = CloneAvatar(incoming, groupId, now, order);
        favorite.Id = $"{groupId}_{favorite.AvatarId}";
        favorite.CreatedAt = previous?.CreatedAt ?? now;
        favorite.UpdatedAt = now;
        if (!string.IsNullOrWhiteSpace(previous?.Notes) && string.IsNullOrWhiteSpace(favorite.Notes)) favorite.Notes = previous.Notes;
        return favorite;
    }
    private static string SyncedAvatarKey(string groupId, string avatarId) => $"{groupId}\n{avatarId}";
    public LibraryData SaveCurrentAvatar(AvatarInput avatar, string groupId)
    {
        avatar.GroupId = groupId;
        avatar.Source = "vrchat";
        return SaveAvatar(avatar);
    }
    public LibraryData SaveRecentAvatar(AvatarInput avatar)
    {
        lock (_gate)
        {
            var lib = Load();
            var now = DateTimeOffset.UtcNow;
            var group = EnsureRecentAvatarGroup(lib, now);
            avatar.GroupId = group.Id;
            avatar.Source = "vrchat-recent";
            if (string.IsNullOrWhiteSpace(avatar.AvatarId)) avatar.AvatarId = avatar.Id;
            if (string.IsNullOrWhiteSpace(avatar.Name)) avatar.Name = string.IsNullOrWhiteSpace(avatar.AvatarId) ? "Unknown avatar" : avatar.AvatarId;

            var existing = !string.IsNullOrWhiteSpace(avatar.AvatarId)
                ? lib.Avatars.FirstOrDefault(x => x.GroupId.Equals(group.Id, StringComparison.OrdinalIgnoreCase) && x.AvatarId.Equals(avatar.AvatarId, StringComparison.OrdinalIgnoreCase))
                : null;
            if (existing is null)
            {
                existing = new AvatarFavorite { Id = NewId("recent"), GroupId = group.Id, CreatedAt = now, Order = 0 };
                lib.Avatars.Add(existing);
            }

            FillAvatar(existing, avatar, now);
            NormalizeRecentAvatarOrder(lib);
            Save(lib);
            return lib;
        }
    }

    private LibraryData Load()
    {
        var lib = JsonSerializer.Deserialize<LibraryData>(File.ReadAllText(_libraryPath), ProgramJson.Options) ?? new LibraryData();
        lib.Groups ??= [];
        lib.Avatars ??= [];
        lib.Groups.RemoveAll(x => x.Id.Equals(UpdatedAvatarGroupId, StringComparison.OrdinalIgnoreCase));
        lib.Avatars.RemoveAll(x => x.GroupId.Equals(UpdatedAvatarGroupId, StringComparison.OrdinalIgnoreCase));
        EnsureDefaultGroups(lib, DateTimeOffset.UtcNow);
        NormalizeOrders(lib);
        return lib;
    }
    private void Save(LibraryData lib, HashSet<string>? removedGroupIds = null)
    {
        Directory.CreateDirectory(_dataDirectory);
        Directory.CreateDirectory(_exportDirectory);
        Directory.CreateDirectory(_backupDirectory);
        EnsureDefaultGroups(lib, DateTimeOffset.UtcNow);
        DeduplicateAvatarFavorites(lib);
        NormalizeOrders(lib);
        File.WriteAllText(_libraryPath, JsonSerializer.Serialize(lib, ProgramJson.Options));
        SaveGroupFiles(lib, removedGroupIds ?? []);
    }
    private void SaveGroupFiles(LibraryData lib, HashSet<string> removedGroupIds)
    {
        var currentFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var groupFileNames = GroupFileNames(lib.Groups);
        Directory.CreateDirectory(GroupFileDirectory(false));
        Directory.CreateDirectory(GroupFileDirectory(true));
        foreach (var group in lib.Groups)
        {
            var path = Path.Combine(GroupFileDirectory(IsSyncedOrSystemGroupFile(group.Id)), groupFileNames[group.Id]);
            currentFiles.Add(Path.GetFullPath(path));
            File.WriteAllText(path, JsonSerializer.Serialize(GroupSummary(group, lib.Avatars.Where(x => x.GroupId == group.Id).OrderBy(x => x.Order)), ProgramJson.Options));
        }
        ArchiveStaleGroupFiles(currentFiles, lib.Groups.Select(x => x.Id).ToHashSet(StringComparer.OrdinalIgnoreCase), removedGroupIds);
    }
    private void ArchiveStaleGroupFiles(HashSet<string> currentFiles, HashSet<string> currentGroupIds, HashSet<string> removedGroupIds)
    {
        var reservedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.GetFileName(_libraryPath),
            "settings.json",
            "vrchat-session.json"
        };
        Directory.CreateDirectory(_backupDirectory);
        foreach (var file in GroupFileCleanupDirectories().SelectMany(path => Directory.Exists(path) ? Directory.EnumerateFiles(path, "*.json", SearchOption.TopDirectoryOnly) : []))
        {
            var fileName = Path.GetFileName(file);
            if (reservedFiles.Contains(fileName) || currentFiles.Contains(Path.GetFullPath(file)))
            {
                continue;
            }

            if (IsLegacyGroupFileForCurrentGroup(fileName, currentGroupIds))
            {
                File.Delete(file);
                continue;
            }

            if (IsGroupFileForCurrentGroup(file, currentGroupIds))
            {
                File.Delete(file);
                continue;
            }

            if (IsGroupFileForRemovedGroup(file, removedGroupIds))
            {
                File.Delete(file);
                continue;
            }

            if (!GroupFileHasAvatars(file))
            {
                File.Delete(file);
                continue;
            }

            var target = UniqueBackupPath(_backupDirectory, fileName);
            File.Move(file, target);
        }
    }
    private string GroupFileDirectory(bool synced) => Path.Combine(_dataDirectory, synced ? "synced" : "local");
    private IEnumerable<string> GroupFileCleanupDirectories()
    {
        yield return _dataDirectory;
        yield return GroupFileDirectory(false);
        yield return GroupFileDirectory(true);
    }
    private static bool IsSyncedOrSystemGroupFile(string groupId) => IsSyncedGroupId(groupId) || IsPinnedSystemGroupId(groupId);
    private ExportResult WriteGroupBackup(LibraryData lib, AvatarGroup group, string reason)
    {
        var backupDirectory = GroupBackupDirectory(group.Id, reason);
        Directory.CreateDirectory(backupDirectory);
        var timestamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss");
        var fileName = $"{timestamp}-{SafeFileNameOrDefault(group.Name, "Group")}-{reason}.json";
        var path = UniqueBackupPath(backupDirectory, fileName);
        File.WriteAllText(path, JsonSerializer.Serialize(GroupSummary(group, lib.Avatars.Where(x => x.GroupId == group.Id).OrderBy(x => x.Order)), ProgramJson.Options));
        BackgroundStore.CopyGroupBackgroundToBackup(group.Id, group.Name, path);
        PruneGroupBackups();
        return new ExportResult(path);
    }
    private AccountBackupResult WriteAccountBackup(LibraryData lib, string reason, AccountBackupSocialData? social = null)
    {
        Directory.CreateDirectory(_accountBackupDirectory);
        var cleanReason = string.IsNullOrWhiteSpace(reason) ? "manual" : SafeFileNameOrDefault(reason, "manual").ToLowerInvariant();
        var payload = CleanAccountBackup(lib, cleanReason, social);
        var timestamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss");
        var path = UniqueBackupPath(_accountBackupDirectory, $"account-avatars-backup-{timestamp}-{cleanReason}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(payload, ProgramJson.Options));
        return new AccountBackupResult(path, payload.CreatedAt, payload.GroupCount, payload.AvatarCount, payload.Reason, AccountBackupRetention, payload.FriendCount, payload.FavoriteFriendCount, payload.WorldCount, payload.UploadedWorldCount);
    }
    private void PruneAccountBackups()
    {
        Directory.CreateDirectory(_accountBackupDirectory);
        var cutoff = DateTime.UtcNow.AddDays(-BackupMaxAgeDays);
        foreach (var oldFile in AccountBackupFiles().Select(path => new FileInfo(path)).Where(file => file.LastWriteTimeUtc < cutoff))
        {
            try { oldFile.Delete(); }
            catch { }
        }

        var files = AccountBackupFiles()
            .Select(path => new FileInfo(path))
            .OrderByDescending(x => x.LastWriteTimeUtc)
            .ThenByDescending(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Skip(AccountBackupRetention);
        foreach (var file in files)
        {
            try { file.Delete(); }
            catch { }
        }
    }
    private IEnumerable<string> AccountBackupFiles()
    {
        Directory.CreateDirectory(_accountBackupDirectory);
        foreach (var path in Directory.EnumerateFiles(_accountBackupDirectory, "account-avatars-backup-*.json", SearchOption.TopDirectoryOnly)) yield return path;
        foreach (var path in Directory.EnumerateFiles(_accountBackupDirectory, "account-backup-*.json", SearchOption.TopDirectoryOnly)) yield return path;
    }
    public void PruneGroupBackups()
    {
        var cutoff = DateTime.UtcNow.AddDays(-BackupMaxAgeDays);
        foreach (var file in GroupBackupFiles().Where(file => file.LastWriteTimeUtc < cutoff))
        {
            DeleteBackupFile(file.Path);
        }

        var files = GroupBackupFiles().ToList();
        DeleteOlderBackups(files
            .Where(file => IsSyncedGroupId(file.GroupId))
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .ThenByDescending(file => file.Name, StringComparer.OrdinalIgnoreCase)
            .Skip(SyncedGroupBackupRetention));

        foreach (var group in files
            .Where(file => IsLimitedSystemBackupGroupId(file.GroupId))
            .GroupBy(file => file.GroupId, StringComparer.OrdinalIgnoreCase))
        {
            DeleteOlderBackups(group
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ThenByDescending(file => file.Name, StringComparer.OrdinalIgnoreCase)
                .Skip(SystemGroupBackupRetention));
        }

        DeleteOlderBackups(files
            .Where(file => !IsSyncedGroupId(file.GroupId)
                && !IsLimitedSystemBackupGroupId(file.GroupId)
                && file.Reason.Equals("deleted", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .ThenByDescending(file => file.Name, StringComparer.OrdinalIgnoreCase)
            .Skip(LocalGroupBackupRetention));

        foreach (var group in files
            .Where(file => !IsSyncedGroupId(file.GroupId)
                && !IsLimitedSystemBackupGroupId(file.GroupId)
                && !file.Reason.Equals("deleted", StringComparison.OrdinalIgnoreCase))
            .GroupBy(file => file.GroupId, StringComparer.OrdinalIgnoreCase))
        {
            DeleteOlderBackups(group
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ThenByDescending(file => file.Name, StringComparer.OrdinalIgnoreCase)
                .Skip(LocalGroupBackupRetention));
        }
    }
    private static void DeleteOlderBackups(IEnumerable<GroupBackupFile> files)
    {
        foreach (var file in files) DeleteBackupFile(file.Path);
    }
    private static void DeleteBackupFile(string path)
    {
        try { File.Delete(path); }
        catch { }

        var backgroundFolder = BackupBackgroundFolderPath(path);
        try
        {
            if (Directory.Exists(backgroundFolder)) Directory.Delete(backgroundFolder, true);
        }
        catch { }
    }
    private static string BackupBackgroundFolderPath(string backupPath) => Path.Combine(
        Path.GetDirectoryName(backupPath) ?? "",
        $"{Path.GetFileNameWithoutExtension(backupPath)}.background");
    private IEnumerable<GroupBackupFile> GroupBackupFiles()
    {
        Directory.CreateDirectory(_backupDirectory);
        foreach (var path in Directory.EnumerateFiles(_backupDirectory, "*.json", SearchOption.AllDirectories))
        {
            var summary = TryReadGroupBackupSummary(path);
            if (summary is null || string.IsNullOrWhiteSpace(summary.Id)) continue;

            var reason = BackupReasonFromName(Path.GetFileName(path));
            if (string.IsNullOrWhiteSpace(reason)) continue;

            FileInfo file;
            try { file = new FileInfo(path); }
            catch { continue; }
            yield return new GroupBackupFile(file.FullName, file.Name, summary.Id, string.IsNullOrWhiteSpace(summary.Name) ? Path.GetFileNameWithoutExtension(path) : summary.Name.Trim(), reason, GroupBackupType(summary.Id, reason), file.LastWriteTimeUtc, file.Length);
        }
    }
    private static AccountBackupFileInfo AccountBackupFileInfo(string path)
    {
        var file = new FileInfo(path);
        var groupCount = 0;
        var avatarCount = 0;
        var friendCount = 0;
        var favoriteFriendCount = 0;
        var worldCount = 0;
        var uploadedWorldCount = 0;
        var reason = "Account backup";
        DateTimeOffset createdAt = file.LastWriteTime;
        try
        {
            var summary = JsonSerializer.Deserialize<AccountBackupExport>(File.ReadAllText(path), ProgramJson.Options);
            if (summary is not null)
            {
                groupCount = summary.GroupCount;
                avatarCount = summary.AvatarCount;
                friendCount = summary.FriendCount;
                favoriteFriendCount = summary.FavoriteFriendCount;
                worldCount = summary.WorldCount;
                uploadedWorldCount = summary.UploadedWorldCount;
                reason = string.IsNullOrWhiteSpace(summary.Reason) ? reason : summary.Reason;
                createdAt = summary.CreatedAt;
            }
        }
        catch { }
        return new AccountBackupFileInfo(file.Name, file.FullName, file.Length, file.LastWriteTime, createdAt, reason, groupCount, avatarCount, friendCount, favoriteFriendCount, worldCount, uploadedWorldCount);
    }
    private static GroupFileSummary? TryReadGroupBackupSummary(string path)
    {
        try { return JsonSerializer.Deserialize<GroupFileSummary>(File.ReadAllText(path), ProgramJson.Options); }
        catch { return null; }
    }
    private static string BackupReasonFromName(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        foreach (var reason in new[] { "pre-replace", "pre-save", "unfavorited", "deleted", "edit" })
        {
            if (name.EndsWith($"-{reason}", StringComparison.OrdinalIgnoreCase)) return reason;
        }
        var dash = name.LastIndexOf('-');
        return dash >= 0 && dash + 1 < name.Length ? name[(dash + 1)..] : "";
    }
    private string GroupBackupDirectory(string groupId, string reason) => Path.Combine(_backupDirectory, GroupBackupType(groupId, reason));
    private static string GroupBackupType(string groupId, string reason)
    {
        if (IsSyncedGroupId(groupId)) return SyncedBackupFolderName;
        if (IsLimitedSystemBackupGroupId(groupId)) return SystemBackupFolderName;
        if (reason.Equals("deleted", StringComparison.OrdinalIgnoreCase)) return DeletedBackupFolderName;
        return LocalBackupFolderName;
    }
    private static string GroupBackupReasonDisplay(string fileName)
    {
        var reason = BackupReasonFromName(fileName);
        return reason.ToLowerInvariant() switch
        {
            "pre-save" => "Edit mode",
            "pre-replace" => "Replace synced group",
            "edit" => "Edit mode",
            "unfavorited" => "Unfavorite All",
            "deleted" => "Deleted group",
            _ => "Cleanup backup"
        };
    }
    private static List<string> OrderedSyncedAvatarIds(LibraryData lib, string groupId, IReadOnlyCollection<string> orderedLocalIds)
    {
        var avatars = lib.Avatars
            .Where(x => x.GroupId.Equals(groupId, StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x.Order)
            .ThenBy(x => x.CreatedAt)
            .ToList();
        if (avatars.Count == 0) return [];

        var uniqueIds = orderedLocalIds
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (uniqueIds.Count != avatars.Count) throw new InvalidOperationException("The synced group order changed. Sync again, then reopen edit mode.");

        var byLocalId = avatars.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
        var ordered = new List<string>();
        foreach (var id in uniqueIds)
        {
            if (!byLocalId.TryGetValue(id, out var avatar)) throw new InvalidOperationException("The synced group order has an unknown avatar. Sync again, then reopen edit mode.");
            var avatarId = avatar.AvatarId?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(avatarId)) throw new InvalidOperationException($"Avatar '{avatar.Name}' is missing a VRChat avatar ID.");
            ordered.Add(avatarId);
        }

        return ordered;
    }
    private static bool GroupFileHasAvatars(string path)
    {
        try
        {
            var summary = JsonSerializer.Deserialize<GroupFileSummary>(File.ReadAllText(path), ProgramJson.Options);
            return summary?.Avatars?.Count > 0;
        }
        catch
        {
            return true;
        }
    }
    private static CleanLibraryExport CleanExport(LibraryData lib) => new(lib.Groups.OrderBy(x => x.Order).Select(g => GroupSummary(g, lib.Avatars.Where(a => a.GroupId == g.Id).OrderBy(a => a.Order))).ToList());
    private static AccountBackupExport CleanAccountBackup(LibraryData lib, string reason, AccountBackupSocialData? social = null)
    {
        var syncedGroupIds = lib.Groups
            .Where(group => group.Id.StartsWith("vrc_", StringComparison.OrdinalIgnoreCase))
            .Select(x => x.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var groups = lib.Groups
            .Where(x => syncedGroupIds.Contains(x.Id))
            .OrderBy(x => x.Order)
            .Select(g => GroupSummary(g, lib.Avatars.Where(a => a.GroupId == g.Id).OrderBy(a => a.Order)))
            .ToList();
        var avatarCount = groups.Sum(x => x.Avatars?.Count ?? 0);
        social ??= new AccountBackupSocialData([], [], [], [], []);
        var favoriteWorldCount = social.FavoriteWorlds.Count;
        var uploadedWorldCount = social.UploadedWorlds.Count;
        return new AccountBackupExport(
            DateTimeOffset.UtcNow,
            reason,
            AccountBackupRetention,
            groups.Count,
            avatarCount,
            groups,
            social.Friends.Count,
            social.FavoriteFriends.Count,
            favoriteWorldCount + uploadedWorldCount,
            uploadedWorldCount,
            social.Friends,
            social.FavoriteFriends,
            social.FavoriteWorlds,
            social.FavoriteWorldGroups,
            social.UploadedWorlds);
    }
    private static GroupFileSummary GroupSummary(AvatarGroup group, IEnumerable<AvatarFavorite> avatars) => new(group.Id, group.Name, group.Description, group.Icon, group.BackgroundFolder, group.BackgroundEffect, avatars.Select(ExportAvatar).ToList());
    private static AvatarInput ExportAvatar(AvatarFavorite avatar) => new()
    {
        Id = avatar.AvatarId,
        GroupId = avatar.GroupId,
        AvatarId = avatar.AvatarId,
        Name = avatar.Name,
        Description = avatar.Description,
        AuthorId = avatar.AuthorId,
        AuthorName = avatar.AuthorName,
        ImageUrl = avatar.ImageUrl,
        ThumbnailImageUrl = avatar.ThumbnailImageUrl,
        ReleaseStatus = avatar.ReleaseStatus,
        Version = avatar.Version,
        Platforms = avatar.Platforms,
        Tags = avatar.Tags,
        SourceUrl = avatar.SourceUrl,
        Notes = avatar.Notes,
        RawJson = avatar.RawJson,
        Source = avatar.Source,
        RemoteCreatedAt = avatar.RemoteCreatedAt,
        RemoteUpdatedAt = avatar.RemoteUpdatedAt,
        RemoteFavoriteId = avatar.RemoteFavoriteId
    };
    private static LibraryData ReadImport(JsonElement payload)
    {
        var imported = new LibraryData();
        if (payload.ValueKind == JsonValueKind.Array)
        {
            foreach (var groupElement in payload.EnumerateArray()) ReadImportedGroup(groupElement, imported);
            return imported;
        }
        if (payload.ValueKind != JsonValueKind.Object) return imported;
        if (payload.TryGetProperty("name", out _) && payload.TryGetProperty("avatars", out var groupAvatarsElement) && groupAvatarsElement.ValueKind == JsonValueKind.Array)
        {
            ReadImportedGroup(payload, imported);
            return imported;
        }
        if (payload.TryGetProperty("groups", out var groupsElement) && groupsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var groupElement in groupsElement.EnumerateArray()) ReadImportedGroup(groupElement, imported);
        }
        if (payload.TryGetProperty("avatars", out var avatarsElement) && avatarsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var avatarElement in avatarsElement.EnumerateArray()) imported.Avatars.Add(ReadImportedAvatar(avatarElement, ""));
        }
        if (imported.Groups.Count == 0 && payload.TryGetProperty("name", out _))
        {
            ReadImportedGroup(payload, imported);
        }
        return imported;
    }
    private static void ReadImportedGroup(JsonElement element, LibraryData imported)
    {
        var group = element.Deserialize<AvatarGroup>(ProgramJson.Options) ?? new AvatarGroup();
        group.Id = string.IsNullOrWhiteSpace(group.Id) ? NewId("import") : group.Id;
        group.Name = string.IsNullOrWhiteSpace(group.Name) ? "Imported Group" : group.Name;
        imported.Groups.Add(group);
        if (!element.TryGetProperty("avatars", out var avatarsElement) || avatarsElement.ValueKind != JsonValueKind.Array) return;
        foreach (var avatarElement in avatarsElement.EnumerateArray())
        {
            imported.Avatars.Add(ReadImportedAvatar(avatarElement, group.Id));
        }
    }
    private static AvatarFavorite ReadImportedAvatar(JsonElement element, string fallbackGroupId)
    {
        var input = element.Deserialize<AvatarInput>(ProgramJson.Options) ?? new AvatarInput();
        if (string.IsNullOrWhiteSpace(input.AvatarId)) input.AvatarId = input.Id;
        if (string.IsNullOrWhiteSpace(input.Name)) input.Name = input.AvatarId;
        if (string.IsNullOrWhiteSpace(input.GroupId)) input.GroupId = fallbackGroupId;
        return new AvatarFavorite
        {
            Id = string.IsNullOrWhiteSpace(input.Id) ? input.AvatarId : input.Id,
            GroupId = input.GroupId,
            AvatarId = input.AvatarId,
            Name = input.Name,
            Description = input.Description,
            AuthorId = input.AuthorId,
            AuthorName = input.AuthorName,
            ImageUrl = input.ImageUrl,
            ThumbnailImageUrl = input.ThumbnailImageUrl,
            ReleaseStatus = input.ReleaseStatus,
            Version = input.Version,
            Platforms = input.Platforms,
            Tags = input.Tags,
            SourceUrl = input.SourceUrl,
            Notes = input.Notes,
            RawJson = input.RawJson,
            Source = input.Source,
            RemoteCreatedAt = input.RemoteCreatedAt,
            RemoteUpdatedAt = input.RemoteUpdatedAt,
            RemoteFavoriteId = input.RemoteFavoriteId
        };
    }
    private static void FillAvatar(AvatarFavorite a, AvatarInput input, DateTimeOffset now)
    {
        a.GroupId = input.GroupId;
        a.AvatarId = input.AvatarId?.Trim() ?? "";
        a.Name = CleanRequired(input.Name, "Avatar name");
        a.Description = input.Description?.Trim() ?? "";
        a.AuthorId = input.AuthorId?.Trim() ?? "";
        a.AuthorName = input.AuthorName?.Trim() ?? "";
        a.ImageUrl = input.ImageUrl?.Trim() ?? "";
        a.ThumbnailImageUrl = input.ThumbnailImageUrl?.Trim() ?? "";
        if (!string.IsNullOrWhiteSpace(input.ImageOverridePath)) a.ImageOverridePath = input.ImageOverridePath.Trim();
        a.ReleaseStatus = input.ReleaseStatus?.Trim() ?? "";
        a.Version = input.Version?.Trim() ?? "";
        a.Platforms = input.Platforms?.Trim() ?? "";
        a.Tags = input.Tags?.Trim() ?? "";
        a.SourceUrl = input.SourceUrl?.Trim() ?? "";
        a.Notes = input.Notes?.Trim() ?? "";
        a.RawJson = input.RawJson?.Trim() ?? "";
        if (!string.IsNullOrWhiteSpace(input.Source)) a.Source = input.Source.Trim();
        a.RemoteCreatedAt = input.RemoteCreatedAt?.Trim() ?? a.RemoteCreatedAt;
        a.RemoteUpdatedAt = input.RemoteUpdatedAt?.Trim() ?? a.RemoteUpdatedAt;
        a.RemoteFavoriteId = input.RemoteFavoriteId?.Trim() ?? a.RemoteFavoriteId;
        a.UpdatedAt = now;
    }
    private static AvatarFavorite CloneAvatar(AvatarFavorite avatar, string groupId, DateTimeOffset now, int order) => new()
    {
        Id = NewId("local"), GroupId = groupId, AvatarId = avatar.AvatarId, Name = avatar.Name, Description = avatar.Description, AuthorId = avatar.AuthorId,
        AuthorName = avatar.AuthorName, ImageUrl = avatar.ImageUrl, ThumbnailImageUrl = avatar.ThumbnailImageUrl, ImageOverridePath = avatar.ImageOverridePath, ReleaseStatus = avatar.ReleaseStatus,
        Version = avatar.Version, Platforms = avatar.Platforms, Tags = avatar.Tags, SourceUrl = avatar.SourceUrl, Notes = avatar.Notes, RawJson = avatar.RawJson,
        Source = avatar.Source, RemoteCreatedAt = avatar.RemoteCreatedAt, RemoteUpdatedAt = avatar.RemoteUpdatedAt, RemoteFavoriteId = avatar.RemoteFavoriteId, Order = order, CreatedAt = now, UpdatedAt = now
    };
    private static AvatarFavorite CloneAvatar(AvatarInput avatar, string groupId, DateTimeOffset now, int order) => new()
    {
        Id = NewId("local"), GroupId = groupId, AvatarId = avatar.AvatarId, Name = avatar.Name, Description = avatar.Description, AuthorId = avatar.AuthorId,
        AuthorName = avatar.AuthorName, ImageUrl = avatar.ImageUrl, ThumbnailImageUrl = avatar.ThumbnailImageUrl, ImageOverridePath = avatar.ImageOverridePath, ReleaseStatus = avatar.ReleaseStatus,
        Version = avatar.Version, Platforms = avatar.Platforms, Tags = avatar.Tags, SourceUrl = avatar.SourceUrl, Notes = avatar.Notes, RawJson = avatar.RawJson,
        Source = avatar.Source, RemoteCreatedAt = avatar.RemoteCreatedAt, RemoteUpdatedAt = avatar.RemoteUpdatedAt, RemoteFavoriteId = avatar.RemoteFavoriteId, Order = order, CreatedAt = now, UpdatedAt = now
    };
    private static List<DeletedAvatarMoveSummary> ArchiveDeletedVrChatAvatars(
        LibraryData lib,
        List<VrChatGroupedAvatar> deletedAvatars,
        Dictionary<string, AvatarFavorite> previousSynced,
        Dictionary<string, AvatarFavorite> previousDeleted,
        HashSet<string> activeAvatarIds,
        DateTimeOffset now)
    {
        var moved = new List<DeletedAvatarMoveSummary>();
        if (deletedAvatars.Count == 0 && lib.Avatars.All(x => !x.GroupId.Equals(DeletedAvatarGroupId, StringComparison.OrdinalIgnoreCase)))
        {
            return moved;
        }

        var group = EnsureDeletedAvatarGroup(lib, now);
        lib.Avatars.RemoveAll(x => x.GroupId.Equals(DeletedAvatarGroupId, StringComparison.OrdinalIgnoreCase) && activeAvatarIds.Contains(x.AvatarId));
        var archivedIds = lib.Avatars
            .Where(x => x.GroupId.Equals(DeletedAvatarGroupId, StringComparison.OrdinalIgnoreCase))
            .Select(x => x.AvatarId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var deleted in deletedAvatars)
        {
            var incoming = deleted.Avatar;
            var avatarId = incoming.AvatarId?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(avatarId) || activeAvatarIds.Contains(avatarId) || archivedIds.Contains(avatarId))
            {
                continue;
            }

            previousSynced.TryGetValue(avatarId, out var oldSynced);
            previousDeleted.TryGetValue(avatarId, out var oldDeleted);
            var archive = CreateDeletedArchiveAvatar(incoming, oldSynced ?? oldDeleted, group.Id, now, NextAvatarOrder(lib, group.Id));
            lib.Avatars.Add(archive);
            archivedIds.Add(avatarId);
            moved.Add(new DeletedAvatarMoveSummary(archive.Name, archive.ReleaseStatus));
        }
        return moved;
    }
    private static AvatarGroup EnsureDeletedAvatarGroup(LibraryData lib, DateTimeOffset now)
    {
        var group = lib.Groups.FirstOrDefault(x => x.Id.Equals(DeletedAvatarGroupId, StringComparison.OrdinalIgnoreCase));
        if (group is null)
        {
            group = new AvatarGroup
            {
                Id = DeletedAvatarGroupId,
                Name = DeletedAvatarGroupName,
                Description = "Archived VRChat favorites whose avatar details are no longer returned by VRChat.",
                Order = NextGroupOrder(lib),
                ReorderLocked = true,
                CreatedAt = now
            };
            lib.Groups.Add(group);
        }

        group.Name = DeletedAvatarGroupName;
        group.ReorderLocked ??= true;
        group.UpdatedAt = now;
        return group;
    }
    private static AvatarFavorite CreateDeletedArchiveAvatar(AvatarInput incoming, AvatarFavorite? previous, string groupId, DateTimeOffset now, int order)
    {
        var source = previous is null ? CloneAvatar(incoming, groupId, now, order) : CloneAvatar(previous, groupId, now, order);
        source.Id = $"{groupId}_{source.AvatarId}";
        source.GroupId = groupId;
        source.Name = string.IsNullOrWhiteSpace(source.Name) ? $"Deleted avatar {source.AvatarId}" : source.Name;
        source.ReleaseStatus = ArchivedReleaseStatus(incoming.ReleaseStatus);
        source.Source = "vrchat-deleted";
        source.RemoteFavoriteId = string.IsNullOrWhiteSpace(incoming.RemoteFavoriteId) ? source.RemoteFavoriteId : incoming.RemoteFavoriteId;
        source.Notes = AppendArchiveNote(source.Notes);
        source.UpdatedAt = now;
        return source;
    }
    private static string AppendArchiveNote(string? notes)
    {
        const string note = "Archived because VRChat still has the favorite record, but the avatar details are no longer available.";
        if (!string.IsNullOrWhiteSpace(notes) && notes.Contains(note, StringComparison.OrdinalIgnoreCase))
        {
            return notes;
        }

        return string.IsNullOrWhiteSpace(notes) ? note : $"{notes.Trim()}\n{note}";
    }
    private static string ArchivedReleaseStatus(string? status)
    {
        var value = status?.Trim() ?? "";
        return value.Equals("private", StringComparison.OrdinalIgnoreCase) || value.Equals("hidden", StringComparison.OrdinalIgnoreCase) ? "private" : "deleted";
    }
    private static LibraryData CreateDefaultLibrary()
    {
        var now = DateTimeOffset.UtcNow;
        var lib = new LibraryData
        {
            Groups = [],
            Avatars = []
        };
        EnsureDefaultGroups(lib, now);
        return lib;
    }
    private static void EnsureDefaultGroups(LibraryData lib, DateTimeOffset now)
    {
        EnsureDefaultSyncedGroups(lib, now);
        if (!lib.Groups.Any(x => !IsSyncedGroupId(x.Id) && !IsPinnedSystemGroupId(x.Id)))
        {
            lib.Groups.Add(CreateDefaultFavoritesGroup(now, NextGroupOrder(lib)));
        }
        EnsureUnfavoriteAvatarGroup(lib, now);
        EnsureRecentAvatarGroup(lib, now);
        EnsureDeletedAvatarGroup(lib, now);
        EnsureGroupSyncSources(lib);
        EnsureDefaultReorderLocks(lib);
    }
    private static void EnsureGroupSyncSources(LibraryData lib)
    {
        foreach (var group in lib.Groups)
        {
            if (group.Id.Equals(UploadedAvatarGroupId, StringComparison.OrdinalIgnoreCase)) group.SyncSource = VrChatUploadedAvatarsSyncSource;
            else if (IsSyncedFavoriteGroupId(group.Id)) group.SyncSource = VrChatFavoritesSyncSource;
        }
    }
    private static void ResetSyncedGroupsToDefaults(LibraryData lib, DateTimeOffset now)
    {
        lib.Avatars.RemoveAll(x => IsSyncedGroupId(x.GroupId)
            || x.GroupId.Equals(UploadedAvatarGroupId, StringComparison.OrdinalIgnoreCase)
            || x.GroupId.Equals(UpdatedAvatarGroupId, StringComparison.OrdinalIgnoreCase));
        lib.Groups.RemoveAll(x => IsSyncedGroupId(x.Id)
            || x.Id.Equals(UploadedAvatarGroupId, StringComparison.OrdinalIgnoreCase)
            || x.Id.Equals(UpdatedAvatarGroupId, StringComparison.OrdinalIgnoreCase));
        EnsureDefaultSyncedGroups(lib, now);
    }
    private static void EnsureDefaultSyncedGroups(LibraryData lib, DateTimeOffset now)
    {
        var missing = Enumerable.Range(1, DefaultSyncedGroupCount)
            .Where(index => !lib.Groups.Any(x => x.Id.Equals(DefaultSyncedGroupId(index), StringComparison.OrdinalIgnoreCase)))
            .ToList();
        var startOrder = lib.Groups.Count == 0 ? 0 : lib.Groups.Min(x => x.Order) - missing.Count;
        for (var i = 0; i < missing.Count; i++)
        {
            lib.Groups.Add(CreateDefaultSyncedGroup(missing[i], now, startOrder + i));
        }
    }
    private static AvatarGroup CreateDefaultSyncedGroup(int index, DateTimeOffset now, int order) => new()
    {
        Id = DefaultSyncedGroupId(index),
        Name = DefaultSyncedGroupName(index),
        Description = "Default empty VRChat favorite group. Log in and sync to load your avatars.",
        SyncSource = VrChatFavoritesSyncSource,
        Order = order,
        ReorderLocked = true,
        CreatedAt = now,
        UpdatedAt = now
    };
    private static string DefaultSyncedGroupId(int index) => $"vrc_avatars{index}";
    private static string DefaultSyncedGroupName(int index) => index <= 1 ? "Favorite Avatars" : $"VRC+ Avatars {index - 1}";
    private static AvatarGroup EnsureUnfavoriteAvatarGroup(LibraryData lib, DateTimeOffset now)
    {
        var group = lib.Groups.FirstOrDefault(x => x.Id.Equals(UnfavoriteAvatarGroupId, StringComparison.OrdinalIgnoreCase));
        if (group is null)
        {
            group = new AvatarGroup
            {
                Id = UnfavoriteAvatarGroupId,
                Name = UnfavoriteAvatarGroupName,
                Description = "Avatars removed from favorites, kept so accidental unfavorites can be recovered.",
                Order = NextGroupOrder(lib),
                ReorderLocked = true,
                CreatedAt = now
            };
            lib.Groups.Add(group);
        }

        group.Name = UnfavoriteAvatarGroupName;
        group.Description = "Avatars removed from favorites, kept so accidental unfavorites can be recovered.";
        group.ReorderLocked ??= true;
        group.UpdatedAt = now;
        return group;
    }
    private static void ArchiveExternallyUnfavoritedAvatars(
        LibraryData lib,
        Dictionary<string, AvatarFavorite> previousSynced,
        HashSet<string> activeAvatarIds,
        HashSet<string> unavailableAvatarIds,
        DateTimeOffset now)
    {
        foreach (var avatar in previousSynced.Values)
        {
            var avatarId = avatar.AvatarId?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(avatarId)
                || activeAvatarIds.Contains(avatarId)
                || unavailableAvatarIds.Contains(avatarId))
            {
                continue;
            }

            ArchiveUnfavoritedAvatar(lib, avatar, now);
        }
    }
    private static void ArchiveUnfavoritedAvatar(LibraryData lib, AvatarFavorite avatar, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(avatar.AvatarId)) return;
        var group = EnsureUnfavoriteAvatarGroup(lib, now);
        var existing = lib.Avatars.FirstOrDefault(x =>
            x.GroupId.Equals(group.Id, StringComparison.OrdinalIgnoreCase) &&
            x.AvatarId.Equals(avatar.AvatarId, StringComparison.OrdinalIgnoreCase));

        if (existing is null)
        {
            existing = CloneAvatar(avatar, group.Id, now, 0);
            existing.Id = $"{group.Id}_{avatar.AvatarId}";
            lib.Avatars.Add(existing);
        }

        FillAvatar(existing, new AvatarInput
        {
            Id = existing.Id,
            GroupId = group.Id,
            AvatarId = avatar.AvatarId,
            Name = avatar.Name,
            AuthorName = avatar.AuthorName,
            AuthorId = avatar.AuthorId,
            ThumbnailImageUrl = avatar.ThumbnailImageUrl,
            ImageUrl = avatar.ImageUrl,
            ReleaseStatus = avatar.ReleaseStatus,
            Version = avatar.Version,
            Platforms = avatar.Platforms,
            Tags = avatar.Tags,
            SourceUrl = avatar.SourceUrl,
            Description = avatar.Description,
            Notes = string.IsNullOrWhiteSpace(avatar.Notes) ? "Archived when unfavorited." : avatar.Notes,
            Source = "unfavorited",
            RawJson = avatar.RawJson,
            RemoteCreatedAt = avatar.RemoteCreatedAt,
            RemoteUpdatedAt = avatar.RemoteUpdatedAt,
            RemoteFavoriteId = avatar.RemoteFavoriteId
        }, now);
        PlaceAvatarAtTop(lib, existing, group.Id);
    }
    private static AvatarGroup CreateDefaultFavoritesGroup(DateTimeOffset now, int order) => new()
    {
        Id = NewId("grp"),
        Name = "Favorites",
        Description = "Default local avatar favorites.",
        Order = order,
        CreatedAt = now,
        UpdatedAt = now
    };
    private static AvatarGroup EnsureRecentAvatarGroup(LibraryData lib, DateTimeOffset now)
    {
        var group = lib.Groups.FirstOrDefault(x => x.Id.Equals(RecentAvatarGroupId, StringComparison.OrdinalIgnoreCase));
        if (group is null)
        {
            group = new AvatarGroup
            {
                Id = RecentAvatarGroupId,
                Name = RecentAvatarGroupName,
                Description = "Avatars equipped through this app or detected as your current avatar.",
                Order = NextGroupOrder(lib),
                ReorderLocked = true,
                CreatedAt = now
            };
            lib.Groups.Add(group);
        }

        group.Name = RecentAvatarGroupName;
        group.ReorderLocked ??= true;
        group.UpdatedAt = now;
        return group;
    }
    private static void NormalizeRecentAvatarOrder(LibraryData lib)
    {
        var order = 0;
        foreach (var avatar in lib.Avatars
            .Where(x => x.GroupId.Equals(RecentAvatarGroupId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.UpdatedAt)
            .ThenByDescending(x => x.CreatedAt))
        {
            avatar.Order = order++;
        }
    }
    private static void DeduplicateAvatarFavorites(LibraryData lib)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lib.Avatars = lib.Avatars
            .OrderBy(x => x.GroupId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Order)
            .ThenBy(x => x.CreatedAt)
            .Where(avatar =>
            {
                var avatarId = avatar.AvatarId?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(avatarId)) return true;
                return seen.Add($"{avatar.GroupId.Trim()}::{avatarId}");
            })
            .ToList();
    }
    private static void EnsureSyncedGroupCapacity(LibraryData lib, string groupId, string? existingId, string? avatarId)
    {
        if (!IsSyncedFavoriteGroupId(groupId))
        {
            return;
        }

        var avatars = lib.Avatars.Where(x => x.GroupId.Equals(groupId, StringComparison.OrdinalIgnoreCase)).ToList();
        if (!string.IsNullOrWhiteSpace(existingId) && avatars.Any(x => x.Id.Equals(existingId, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        if (avatars.Count >= SyncedGroupAvatarLimit)
        {
            throw new InvalidOperationException($"Synced VRChat favorite groups can only contain {SyncedGroupAvatarLimit} avatars.");
        }
    }
    private static bool IsSyncedGroupId(string groupId) =>
        IsSyncedFavoriteGroupId(groupId) || groupId.Equals(UploadedAvatarGroupId, StringComparison.OrdinalIgnoreCase);
    private static bool IsSyncedFavoriteGroupId(string groupId) =>
        groupId.StartsWith("vrc_", StringComparison.OrdinalIgnoreCase);
    private static bool IsLimitedSystemBackupGroupId(string groupId) =>
        groupId.Equals(RecentAvatarGroupId, StringComparison.OrdinalIgnoreCase) ||
        groupId.Equals(DeletedAvatarGroupId, StringComparison.OrdinalIgnoreCase);
    private static bool IsPinnedSystemGroupId(string groupId) =>
        groupId.Equals(UnfavoriteAvatarGroupId, StringComparison.OrdinalIgnoreCase) ||
        groupId.Equals(RecentAvatarGroupId, StringComparison.OrdinalIgnoreCase) ||
        groupId.Equals(DeletedAvatarGroupId, StringComparison.OrdinalIgnoreCase) ||
        groupId.Equals(UploadedAvatarGroupId, StringComparison.OrdinalIgnoreCase) ||
        groupId.Equals(UpdatedAvatarGroupId, StringComparison.OrdinalIgnoreCase);
    private static bool IsDefaultReorderLockedGroupId(string groupId) => IsSyncedGroupId(groupId) || IsPinnedSystemGroupId(groupId);
    private static bool IsGroupReorderLocked(AvatarGroup group) => IsDefaultReorderLockedGroupId(group.Id);
    private static void EnsureDefaultReorderLocks(LibraryData lib)
    {
        foreach (var group in lib.Groups.Where(x => IsDefaultReorderLockedGroupId(x.Id)))
        {
            group.ReorderLocked = true;
        }
    }
    private static void NormalizeOrders(LibraryData lib)
    {
        var order = 0;
        lib.Groups = lib.Groups
            .OrderBy(GroupBucket)
            .ThenBy(GroupBucketOrder)
            .ThenBy(x => x.Order)
            .ThenBy(x => x.CreatedAt)
            .ToList();
        foreach (var group in lib.Groups) group.Order = order++;
        foreach (var set in lib.Avatars.GroupBy(x => x.GroupId))
        {
            order = 0;
            foreach (var avatar in set.OrderBy(x => x.Order).ThenBy(x => x.CreatedAt)) avatar.Order = order++;
        }
    }
    private static int GroupBucket(AvatarGroup group)
    {
        if (group.Id.Equals(UploadedAvatarGroupId, StringComparison.OrdinalIgnoreCase)) return 1;
        if (IsSyncedFavoriteGroupId(group.Id)) return 0;
        if (group.Id.Equals(UpdatedAvatarGroupId, StringComparison.OrdinalIgnoreCase)) return 2;
        if (group.Id.Equals(UnfavoriteAvatarGroupId, StringComparison.OrdinalIgnoreCase)) return 4;
        if (group.Id.Equals(RecentAvatarGroupId, StringComparison.OrdinalIgnoreCase)) return 5;
        if (group.Id.Equals(DeletedAvatarGroupId, StringComparison.OrdinalIgnoreCase)) return 6;
        return 3;
    }
    private static int GroupBucketOrder(AvatarGroup group)
    {
        var match = System.Text.RegularExpressions.Regex.Match(group.Id, @"^vrc_avatars(?<index>\d+)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success && int.TryParse(match.Groups["index"].Value, out var index) ? index : 0;
    }
    private static int NextGroupOrder(LibraryData lib) => lib.Groups.Count == 0 ? 0 : lib.Groups.Max(x => x.Order) + 1;
    private static int NextAvatarOrder(LibraryData lib, string groupId) => lib.Avatars.Where(x => x.GroupId == groupId).DefaultIfEmpty().Max(x => x?.Order ?? -1) + 1;
    private static void ShiftAvatarOrdersDown(LibraryData lib, string groupId, string excludeId = "")
    {
        foreach (var avatar in lib.Avatars.Where(x => x.GroupId.Equals(groupId, StringComparison.OrdinalIgnoreCase) && !x.Id.Equals(excludeId, StringComparison.OrdinalIgnoreCase)))
        {
            avatar.Order++;
        }
    }
    private static void PlaceAvatarAtTop(LibraryData lib, AvatarFavorite avatar, string groupId)
    {
        ShiftAvatarOrdersDown(lib, groupId, avatar.Id);
        avatar.GroupId = groupId;
        avatar.Order = 0;
    }
    private static bool AvatarExistsInGroup(LibraryData lib, string groupId, string? avatarId, string? excludeId = null)
    {
        var ids = new[] { avatarId, excludeId }
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x!.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ids.Count == 0) return false;
        return lib.Avatars.Any(x =>
            !x.Id.Equals(excludeId ?? "", StringComparison.OrdinalIgnoreCase) &&
            x.GroupId.Equals(groupId, StringComparison.OrdinalIgnoreCase) &&
            (ids.Contains(x.AvatarId ?? "") || ids.Contains(x.Id)));
    }
    private static string AvatarCopyIdentity(AvatarFavorite avatar) =>
        string.IsNullOrWhiteSpace(avatar.AvatarId) ? avatar.Id.Trim() : avatar.AvatarId.Trim();
    private static string UniqueGroupName(LibraryData lib, string? baseName)
    {
        var clean = string.IsNullOrWhiteSpace(baseName) ? "Imported Group" : baseName.Trim();
        var names = lib.Groups.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!names.Contains(clean)) return clean;
        for (var i = 2; ; i++) if (!names.Contains($"{clean} {i}")) return $"{clean} {i}";
    }
    private static string CleanRequired(string? value, string label) => string.IsNullOrWhiteSpace(value) ? throw new InvalidOperationException($"{label} is required.") : value.Trim();
    private static string CleanGroupIcon(string? value)
    {
        var icon = value?.Trim() ?? "";
        if (icon.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)) return icon.Length <= 40000 ? icon : "";
        return icon.Length <= 32 ? icon : icon[..32];
    }
    private static string CleanBackgroundEffect(string? value)
    {
        var effect = value?.Trim().ToLowerInvariant() ?? "global";
        return effect is "" or "global" or "aurora" or "aurorasnow" or "blizzard" or "embers" or "fog" or "pulse" or "lowpoly" or "matrix" or "nebula" or "particles" or "flow" or "rain" or "snow" or "stars" or "thunderstorm" or "noise" or "noise2" ? effect : "global";
    }
    private static string NormalizeGroupBackgroundFolder(string groupId, string groupName, string? value) =>
        string.IsNullOrWhiteSpace(value) ? "" : RelativeGroupBackgroundFolder(groupId, groupName);
    private static string RelativeGroupBackgroundFolder(string groupId, string groupName) =>
        Path.Combine("Custom Background", "Groups", $"{SafeFileNameOrDefault(groupName, "Group")} - {SafeFileNameOrDefault(groupId, "group")}");
    private static string PickAvatarImageFile()
    {
        string path = "";
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var dialog = new OpenFileDialog
                {
                    Title = "Replace Avatar Image",
                    Filter = "Image files|*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.webp|All files|*.*",
                    Multiselect = false,
                    CheckFileExists = true
                };
                if (dialog.ShowDialog() == DialogResult.OK) path = dialog.FileName;
            }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw error;
        return path;
    }
    private static void DeleteAvatarImageFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var root = Path.GetFullPath(AppPaths.AvatarImageDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var candidate = Path.GetFullPath(path);
            if (!candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(candidate)) return;
            File.Delete(candidate);
        }
        catch { }
    }
    private static string NewId(string prefix) => $"{prefix}_{Guid.NewGuid():N}";
    private static string SafeFileName(string name) => string.Join("_", name.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries)).Trim();
    private static string SafeFileNameOrDefault(string name, string fallback)
    {
        var safe = SafeFileName(name);
        return string.IsNullOrWhiteSpace(safe) ? fallback : safe;
    }
    private static Dictionary<string, string> GroupFileNames(IEnumerable<AvatarGroup> groups)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fileNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups.OrderBy(x => x.Order).ThenBy(x => x.CreatedAt))
        {
            var baseName = SafeFileNameOrDefault(group.Name, "Group");
            var fileName = $"{baseName}.json";
            for (var i = 2; !used.Add(fileName); i++)
            {
                fileName = $"{baseName} {i}.json";
            }
            fileNames[group.Id] = fileName;
        }
        return fileNames;
    }
    private static bool IsLegacyGroupFileForCurrentGroup(string fileName, HashSet<string> currentGroupIds)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        return currentGroupIds.Any(groupId => name.EndsWith($"-{groupId}", StringComparison.OrdinalIgnoreCase));
    }
    private static bool IsGroupFileForCurrentGroup(string path, HashSet<string> currentGroupIds)
    {
        try
        {
            var summary = JsonSerializer.Deserialize<GroupFileSummary>(File.ReadAllText(path), ProgramJson.Options);
            return !string.IsNullOrWhiteSpace(summary?.Id) && currentGroupIds.Contains(summary.Id);
        }
        catch
        {
            return false;
        }
    }
    private static bool IsGroupFileForRemovedGroup(string path, HashSet<string> removedGroupIds)
    {
        if (removedGroupIds.Count == 0) return false;
        try
        {
            var summary = JsonSerializer.Deserialize<GroupFileSummary>(File.ReadAllText(path), ProgramJson.Options);
            return !string.IsNullOrWhiteSpace(summary?.Id) && removedGroupIds.Contains(summary.Id);
        }
        catch
        {
            return false;
        }
    }
    private static string UniqueBackupPath(string backupDirectory, string fileName)
    {
        var target = Path.Combine(backupDirectory, fileName);
        if (!File.Exists(target)) return target;
        var name = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        return Path.Combine(backupDirectory, $"{name}-{DateTimeOffset.Now:yyyyMMddHHmmssfff}{extension}");
    }
    private static string ResolveBackupPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("Choose a backup file.");
        var root = Path.GetFullPath(AppPaths.BackupsDirectory);
        var fullPath = Path.GetFullPath(path);
        if (!fullPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && !fullPath.Equals(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Backup file must be inside the Backups folder.");
        }
        if (!File.Exists(fullPath)) throw new InvalidOperationException("Backup file not found.");
        return fullPath;
    }
}

internal sealed class AppSettingsStore
{
    private static readonly AppSettings DefaultSettings = new(10, 10, "#303735", 20, 35, "#303735", true, true, "", true, "F8", "Ctrl+R", "Ctrl+Alt+R", "", "avatars", 85, 100, 8, 8, 360, 522, 18);
    private readonly string _settingsPath = AppPaths.SettingsPath;
    public AppSettings Get()
    {
        if (!File.Exists(_settingsPath)) return Save(DefaultSettings);
        try { return Normalize(JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_settingsPath), ProgramJson.Options) ?? DefaultSettings); }
        catch { return Save(DefaultSettings); }
    }
    public AppSettings Save(AppSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        var normalized = Normalize(settings);
        File.WriteAllText(_settingsPath, JsonSerializer.Serialize(normalized, ProgramJson.Options));
        return normalized;
    }
    private static AppSettings Normalize(AppSettings s)
    {
        var grid = s.SchemaVersion < 2 && s.GridSize == 4 ? DefaultSettings.GridSize : Math.Clamp(s.GridSize, 3, 10);
        var databaseGrid = s.DatabaseGridSize == 0 ? grid : Math.Clamp(s.DatabaseGridSize, 3, 10);
        var color = string.IsNullOrWhiteSpace(s.ThemeColor) || !System.Text.RegularExpressions.Regex.IsMatch(s.ThemeColor, "^#[0-9a-fA-F]{6}$") ? DefaultSettings.ThemeColor : s.ThemeColor;
        var opacity = s.SchemaVersion < 4 && s.BackgroundOpacity == 18 ? 20 : Math.Clamp(s.BackgroundOpacity, 0, 100);
        var panelOpacity = s.SchemaVersion < 6 && s.PanelOpacity == 0 ? DefaultSettings.PanelOpacity : Math.Clamp(s.PanelOpacity, 0, 100);
        var panelColor = string.IsNullOrWhiteSpace(s.PanelColor) || !System.Text.RegularExpressions.Regex.IsMatch(s.PanelColor, "^#[0-9a-fA-F]{6}$") ? color : s.PanelColor;
        var panelSynced = s.SchemaVersion < 6 || s.PanelColorSynced;
        var overlayPanel = string.IsNullOrWhiteSpace(s.OverlayDefaultPanel) ? DefaultSettings.OverlayDefaultPanel : s.OverlayDefaultPanel.Trim().ToLowerInvariant();
        if (!new[] { "avatars", "friends" }.Contains(overlayPanel)) overlayPanel = DefaultSettings.OverlayDefaultPanel;
        var overlayOpacity = s.SchemaVersion < 10 && s.OverlayOpacity == 0 ? DefaultSettings.OverlayOpacity : Math.Clamp(s.SchemaVersion < 12 && s.OverlayOpacity == 86 ? DefaultSettings.OverlayOpacity : s.OverlayOpacity, 45, 100);
        var overlayScale = s.SchemaVersion < 10 && s.OverlayScale == 0 ? DefaultSettings.OverlayScale : Math.Clamp(s.OverlayScale, 80, 135);
        var hotkey = string.IsNullOrWhiteSpace(s.OverlayHotkey) ? DefaultSettings.OverlayHotkey : s.OverlayHotkey.Trim();
        if (s.SchemaVersion < 11 && hotkey.Equals("Ctrl+Shift+O", StringComparison.OrdinalIgnoreCase)) hotkey = DefaultSettings.OverlayHotkey;
        hotkey = OverlayHotkeyPoller.NormalizeDisplayHotkey(hotkey, DefaultSettings.OverlayHotkey);
        var databaseRandomHotkey = string.IsNullOrWhiteSpace(s.DatabaseRandomHotkey) ? DefaultSettings.DatabaseRandomHotkey : s.DatabaseRandomHotkey.Trim();
        if (s.SchemaVersion < 14 && databaseRandomHotkey.Equals("Ctrl+Alt+R", StringComparison.OrdinalIgnoreCase)) databaseRandomHotkey = DefaultSettings.DatabaseRandomHotkey;
        databaseRandomHotkey = OverlayHotkeyPoller.NormalizeDisplayHotkey(databaseRandomHotkey, DefaultSettings.DatabaseRandomHotkey);
        var favoriteRandomHotkey = string.IsNullOrWhiteSpace(s.FavoriteRandomHotkey) ? DefaultSettings.FavoriteRandomHotkey : s.FavoriteRandomHotkey.Trim();
        favoriteRandomHotkey = OverlayHotkeyPoller.NormalizeDisplayHotkey(favoriteRandomHotkey, DefaultSettings.FavoriteRandomHotkey);
        var databaseRandomVrBinding = SteamVrControllerPoller.NormalizeBinding(s.DatabaseRandomVrBinding);
        var overlayX = s.SchemaVersion < 11 && s.OverlayX == 0 ? DefaultSettings.OverlayX : Math.Clamp(s.OverlayX, -10000, 10000);
        var overlayY = s.SchemaVersion < 11 && s.OverlayY == 0 ? DefaultSettings.OverlayY : Math.Clamp(s.OverlayY, -10000, 10000);
        if (s.SchemaVersion < 18 && overlayX == DefaultSettings.OverlayX && overlayY == 16) overlayY = DefaultSettings.OverlayY;
        var overlayWidth = DefaultSettings.OverlayWidth;
        var overlayHeight = s.SchemaVersion < 11 && s.OverlayHeight == 0 ? DefaultSettings.OverlayHeight : Math.Clamp(s.OverlayHeight, 420, 800);
        return new AppSettings(grid, databaseGrid, color, opacity, panelOpacity, panelColor, panelSynced, s.BlurEnabled, s.BackgroundEffect ?? "", s.OverlayEnabled, hotkey, databaseRandomHotkey, favoriteRandomHotkey, databaseRandomVrBinding, overlayPanel, overlayOpacity, overlayScale, overlayX, overlayY, overlayWidth, overlayHeight, 18);
    }
}

internal sealed class MessageHistoryStore
{
    private readonly string _path = AppPaths.MessageHistoryPath;
    private readonly object _gate = new();

    public List<PersistedMessageSummary> Load()
    {
        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            if (!File.Exists(_path)) File.WriteAllText(_path, "[]");
            try
            {
                return JsonSerializer.Deserialize<List<PersistedMessageSummary>>(File.ReadAllText(_path), ProgramJson.Options) ?? [];
            }
            catch
            {
                return Save([]);
            }
        }
    }

    public List<PersistedMessageSummary> Save(List<PersistedMessageSummary> items)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var normalized = (items ?? [])
                .Where(x => !string.IsNullOrWhiteSpace(x.Id) && (!string.IsNullOrWhiteSpace(x.SenderUserId) || !string.IsNullOrWhiteSpace(x.SenderUsername)))
                .GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.First())
                .OrderByDescending(x => ParseDate(x.CreatedAt))
                .Take(2000)
                .ToList();
            File.WriteAllText(_path, JsonSerializer.Serialize(normalized, ProgramJson.Options));
            return normalized;
        }
    }

    public List<PersistedMessageSummary> Clear() => Save([]);

    private static DateTimeOffset ParseDate(string value) =>
        DateTimeOffset.TryParse(value, out var parsed) ? parsed : DateTimeOffset.MinValue;
}

internal sealed class AppStateStore
{
    public static readonly AppStateStore Shared = new();
    private readonly string _path = AppPaths.AppStatePath;
    private readonly object _gate = new();
    private Dictionary<string, JsonElement> _items = new(StringComparer.OrdinalIgnoreCase);
    private bool _initialized;

    public Dictionary<string, JsonElement> Load()
    {
        lock (_gate)
        {
            EnsureInitialized();
            if (!_items.TryGetValue("vrcneph.activityAvatarLogVersion", out var version) || version.ValueKind != JsonValueKind.Number || version.GetInt32() < 2)
            {
                _items["vrcneph.activityAvatarLogVersion"] = JsonSerializer.SerializeToElement(2, ProgramJson.Options);
                _items["vrcneph.activityAvatarLog"] = JsonSerializer.SerializeToElement(Array.Empty<object>(), ProgramJson.Options);
                PersistLocked();
            }
            return _items.ToDictionary(x => x.Key, x => x.Value.Clone(), StringComparer.OrdinalIgnoreCase);
        }
    }

    public Dictionary<string, JsonElement> Reload()
    {
        lock (_gate)
        {
            _initialized = false;
            _items = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            return Load();
        }
    }

    public object Save(AppStateSaveInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Key)) return new { ok = false };
        lock (_gate)
        {
            EnsureInitialized();
            _items[input.Key.Trim()] = input.Value.Clone();
            PersistLocked();
            return new { ok = true };
        }
    }

    public object Remove(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return new { removed = false };
        lock (_gate)
        {
            EnsureInitialized();
            var removed = _items.Remove(key.Trim());
            if (removed) PersistLocked();
            return new { removed };
        }
    }

    private void EnsureInitialized()
    {
        if (_initialized) return;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        if (File.Exists(_path))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(_path), ProgramJson.Options);
                if (loaded is not null) _items = new Dictionary<string, JsonElement>(loaded, StringComparer.OrdinalIgnoreCase);
            }
            catch { _items = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase); }
        }
        _initialized = true;
    }

    private void PersistLocked()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = $"{_path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(_items, ProgramJson.Options));
        File.Move(temporary, _path, true);
    }
}

internal sealed class AppLogStore
{
    private static readonly JsonSerializerOptions LogJsonOptions = new(ProgramJson.Options) { WriteIndented = false };
    private readonly string _directory = AppPaths.LogsDirectory;
    private readonly string _logPath = Path.Combine(AppPaths.LogsDirectory, "vrcneph.log.jsonl");
    private readonly object _gate = new();

    public AppLogList List(int limit = 300)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(_directory);
            if (!File.Exists(_logPath)) return new AppLogList(_directory, []);
            var entries = ReadEntries()
                .OrderByDescending(x => x.Timestamp)
                .Take(Math.Clamp(limit, 1, 1000))
                .ToList();
            return new AppLogList(_directory, entries);
        }
    }

    public AppLogList Clear()
    {
        lock (_gate)
        {
            Directory.CreateDirectory(_directory);
            File.WriteAllText(_logPath, "");
            return new AppLogList(_directory, []);
        }
    }

    public void Info(string area, string message, string detail = "") => Write("Info", area, message, detail);
    public void Warn(string area, string message, string detail = "") => Write("Warning", area, message, detail);
    public void Error(string area, string message, string detail = "") => Write("Error", area, message, detail);

    private void Write(string level, string area, string message, string detail)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(_directory);
            var entry = new AppLogEntry(DateTimeOffset.Now, level, area, message, detail);
            File.AppendAllText(_logPath, JsonSerializer.Serialize(entry, LogJsonOptions) + Environment.NewLine);
            TrimIfNeeded();
        }
    }

    private void TrimIfNeeded()
    {
        var file = new FileInfo(_logPath);
        if (!file.Exists || file.Length < 1024 * 1024) return;
        var lines = File.ReadLines(_logPath).TakeLast(1000).ToList();
        File.WriteAllLines(_logPath, lines);
    }

    private List<AppLogEntry> ReadEntries()
    {
        try
        {
            return ExtractJsonObjects(File.ReadAllText(_logPath))
                .Select(TryRead)
                .Where(x => x is not null)
                .Cast<AppLogEntry>()
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private static IEnumerable<string> ExtractJsonObjects(string text)
    {
        var depth = 0;
        var start = -1;
        var inString = false;
        var escaped = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                    continue;
                }
                if (c == '\\')
                {
                    escaped = true;
                    continue;
                }
                if (c == '"') inString = false;
                continue;
            }

            if (c == '"')
            {
                inString = true;
                continue;
            }
            if (c == '{')
            {
                if (depth == 0) start = i;
                depth++;
                continue;
            }
            if (c != '}' || depth <= 0) continue;
            depth--;
            if (depth == 0 && start >= 0)
            {
                yield return text[start..(i + 1)];
                start = -1;
            }
        }
    }

    private static AppLogEntry? TryRead(string value)
    {
        try { return JsonSerializer.Deserialize<AppLogEntry>(value, ProgramJson.Options); }
        catch { return null; }
    }
}

internal sealed class AppDataStore
{
    public static readonly AppDataStore Shared = new();
    private readonly string _path = AppPaths.InternalStatePath;
    private readonly object _gate = new();
    private PersistedState _state = new();
    private bool _initialized;

    public void Initialize()
    {
        lock (_gate) EnsureInitialized();
    }

    public SyncHealthResult GetSyncHealth()
    {
        lock (_gate)
        {
            EnsureInitialized();
            var last = _state.SyncRuns.OrderByDescending(x => x.Sequence).FirstOrDefault();
            var latestActions = LatestActions();
            var pendingActions = latestActions.Count(x => x.Status is "queued" or "running" or "retrying" or "waiting");
            var failedActions = latestActions.Count(x => x.Status == "failed");
            var openConflicts = _state.SyncConflicts.Count(x => !x.Resolved);
            var since = DateTimeOffset.UtcNow.AddDays(-1);
            var recentChanges = _state.MetadataHistory.Count(x => DateTimeOffset.TryParse(x.ChangedAt, out var value) && value >= since);
            return new SyncHealthResult(
                _path,
                last?.Timestamp,
                last?.Succeeded ?? false,
                last?.Summary ?? "",
                last?.Error ?? "",
                pendingActions,
                failedActions,
                openConflicts,
                recentChanges,
                _state.MetadataHistory.Count);
        }
    }

    public SyncConflictListResult ListSyncConflicts(int limit = 80)
    {
        lock (_gate)
        {
            EnsureInitialized();
            return new SyncConflictListResult(_state.SyncConflicts
                .OrderByDescending(x => x.Id)
                .Take(Math.Clamp(limit, 1, 300))
                .Select(x => new SyncConflictRecord(x.Id, x.DetectedAt, x.Kind, x.GroupId, x.GroupName, x.AvatarId, x.AvatarName, x.Detail, x.Resolved))
                .ToList());
        }
    }

    public object ResolveSyncConflict(string id)
    {
        if (!long.TryParse(id, out var conflictId)) return new { resolved = false };
        return ResolveSyncConflicts([conflictId]);
    }

    public object ResolveSyncConflicts(IEnumerable<long> ids)
    {
        var conflictIds = ids.Where(x => x > 0).Distinct().ToList();
        if (conflictIds.Count == 0) return new { resolved = 0 };
        lock (_gate)
        {
            EnsureInitialized();
            var resolved = 0;
            foreach (var conflictId in conflictIds)
            {
                var conflict = _state.SyncConflicts.FirstOrDefault(x => x.Id == conflictId);
                if (conflict is null || conflict.Resolved) continue;
                conflict.Resolved = true;
                resolved++;
            }
            if (resolved > 0) SaveStateLocked();
            return new { resolved };
        }
    }

    public object RecordSyncAction(SyncActionRecordInput input)
    {
        lock (_gate)
        {
            EnsureInitialized();
            _state.SyncActions.Add(new SyncActionState
            {
                ActionId = input.Id?.Trim() ?? "",
                Timestamp = DateTimeOffset.UtcNow.ToString("O"),
                Kind = input.Kind?.Trim() ?? "",
                Label = input.Label?.Trim() ?? "",
                Status = input.Status?.Trim() ?? "",
                Attempt = input.Attempt,
                Error = input.Error?.Trim() ?? "",
                Payload = input.Payload?.Trim() ?? "",
                Sequence = NextSequence()
            });
            SaveStateLocked();
            return new { ok = true };
        }
    }

    public void UpsertLocalAvatarEncounters(IEnumerable<LocalAvatarEncounter> encounters)
    {
        var items = encounters.Where(x => !string.IsNullOrWhiteSpace(x.AvatarId)).ToList();
        if (items.Count == 0) return;
        lock (_gate)
        {
            EnsureInitialized();
            foreach (var item in items)
            {
                var id = item.AvatarId.Trim();
                if (!_state.LocalAvatarEncounters.TryGetValue(id, out var existing))
                {
                    _state.LocalAvatarEncounters[id] = new LocalEncounterState
                    {
                        AvatarId = id,
                        AvatarName = item.AvatarName ?? "",
                        UserId = item.UserId ?? "",
                        DisplayName = item.DisplayName ?? "",
                        FirstSeen = item.Timestamp ?? "",
                        LastSeen = item.Timestamp ?? "",
                        WorldName = item.WorldName ?? "",
                        Location = item.Location ?? "",
                        WorldId = item.WorldId ?? "",
                        LogFile = item.LogFile ?? "",
                        SeenCount = 1
                    };
                    continue;
                }

                existing.AvatarName = string.IsNullOrWhiteSpace(item.AvatarName) ? existing.AvatarName : item.AvatarName;
                existing.UserId = string.IsNullOrWhiteSpace(item.UserId) ? existing.UserId : item.UserId;
                existing.DisplayName = string.IsNullOrWhiteSpace(item.DisplayName) ? existing.DisplayName : item.DisplayName;
                existing.WorldName = string.IsNullOrWhiteSpace(item.WorldName) ? existing.WorldName : item.WorldName;
                existing.Location = string.IsNullOrWhiteSpace(item.Location) ? existing.Location : item.Location;
                existing.WorldId = string.IsNullOrWhiteSpace(item.WorldId) ? existing.WorldId : item.WorldId;
                existing.LogFile = string.IsNullOrWhiteSpace(item.LogFile) ? existing.LogFile : item.LogFile;
                if (IsLater(item.Timestamp ?? "", existing.LastSeen)) existing.LastSeen = item.Timestamp ?? existing.LastSeen;
                if (string.IsNullOrWhiteSpace(existing.FirstSeen) || IsEarlier(item.Timestamp ?? "", existing.FirstSeen)) existing.FirstSeen = item.Timestamp ?? existing.FirstSeen;
                existing.SeenCount = Math.Max(existing.SeenCount, 1);
            }
            SaveStateLocked();
        }
    }

    public AvatarInput? FindLocalAvatarEncounter(string avatarId, string userId, string displayName, string avatarName)
    {
        lock (_gate)
        {
            EnsureInitialized();
            var idValue = avatarId?.Trim() ?? "";
            var userValue = userId?.Trim() ?? "";
            var match = _state.LocalAvatarEncounters.Values
                .Where(x =>
                    (!string.IsNullOrWhiteSpace(idValue) && string.Equals(x.AvatarId, idValue, StringComparison.OrdinalIgnoreCase)) ||
                    (string.IsNullOrWhiteSpace(idValue) && !string.IsNullOrWhiteSpace(userValue) && string.Equals(x.UserId, userValue, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(x => ParseTimestamp(x.LastSeen))
                .FirstOrDefault();
            if (match is null) return null;
            var id = match.AvatarId;
            var seen = match.LastSeen;
            var world = match.WorldName;
            return new AvatarInput { AvatarId = id, SourceUrl = $"https://vrchat.com/home/avatar/{id}", Notes = $"Found in VRCNeph's local encounter cache. Last seen {seen}{(string.IsNullOrWhiteSpace(world) ? "" : $" in {world}") }.", Source = "local-encounter" };
        }
    }

    public SyncActionListResult ListSyncActions(int limit = 80)
    {
        lock (_gate)
        {
            EnsureInitialized();
            return new SyncActionListResult(LatestActions()
                .Where(x => x.Status != "dismissed")
                .OrderByDescending(x => x.Sequence)
                .Take(Math.Clamp(limit, 1, 300))
                .Select(x => new SyncActionRecord(x.ActionId, x.Timestamp, x.Kind, x.Label, x.Status, x.Attempt, x.Error, x.Payload))
                .ToList());
        }
    }

    public object DismissSyncAction(string actionId)
    {
        if (string.IsNullOrWhiteSpace(actionId)) return new { dismissed = false };
        lock (_gate)
        {
            EnsureInitialized();
            var current = LatestActions().FirstOrDefault(x => string.Equals(x.ActionId, actionId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (current is null) return new { dismissed = false };
            _state.SyncActions.Add(new SyncActionState
            {
                Sequence = NextSequence(),
                ActionId = current.ActionId,
                Timestamp = DateTimeOffset.UtcNow.ToString("O"),
                Kind = current.Kind,
                Label = current.Label,
                Status = "dismissed",
                Attempt = current.Attempt,
                Error = "",
                Payload = current.Payload
            });
            SaveStateLocked();
            return new { dismissed = true };
        }
    }

    public MetadataHistoryListResult ListMetadataHistory(int limit = 120)
    {
        lock (_gate)
        {
            EnsureInitialized();
            return new MetadataHistoryListResult(_state.MetadataHistory
                .OrderByDescending(x => x.Sequence)
                .Take(Math.Clamp(limit, 1, 500))
                .Select(x => new MetadataHistoryRecord(x.ChangedAt, x.AvatarId, x.ChangeType, x.OldName, x.NewName, x.OldAuthor, x.NewAuthor, x.OldStatus, x.NewStatus, x.OldRemoteUpdatedAt, x.NewRemoteUpdatedAt))
                .ToList());
        }
    }


    public void RecordSyncResult(VrChatSyncResult result, bool succeeded, string error)
    {
        lock (_gate)
        {
            EnsureInitialized();
            _state.SyncRuns.Add(new SyncRunState
            {
                Sequence = NextSequence(),
                Timestamp = DateTimeOffset.UtcNow.ToString("O"),
                Succeeded = succeeded,
                Summary = $"Groups {result.GroupsSynced}, avatars {result.AvatarsSynced}, updated {result.UpdatedAvatars}, uploaded {result.UploadedAvatars}, deleted/private {result.MovedToDeleted}",
                Error = error ?? ""
            });
            SaveStateLocked();
        }
    }

    public void RecordSyncFailure(string error)
    {
        lock (_gate)
        {
            EnsureInitialized();
            _state.SyncRuns.Add(new SyncRunState
            {
                Sequence = NextSequence(),
                Timestamp = DateTimeOffset.UtcNow.ToString("O"),
                Succeeded = false,
                Summary = "Favorites sync failed.",
                Error = error ?? ""
            });
            SaveStateLocked();
        }
    }

    public void RecordAvatarMetadataChange(AvatarInput before, AvatarInput after, string changeType)
    {
        var avatarId = string.IsNullOrWhiteSpace(after.AvatarId) ? before.AvatarId : after.AvatarId;
        if (string.IsNullOrWhiteSpace(avatarId)) return;
        lock (_gate)
        {
            EnsureInitialized();
            _state.MetadataHistory.Add(new MetadataHistoryState
            {
                Sequence = NextSequence(),
                ChangedAt = DateTimeOffset.UtcNow.ToString("O"),
                AvatarId = avatarId,
                ChangeType = changeType ?? "",
                OldName = before.Name ?? "",
                NewName = after.Name ?? "",
                OldAuthor = before.AuthorName ?? "",
                NewAuthor = after.AuthorName ?? "",
                OldStatus = before.ReleaseStatus ?? "",
                NewStatus = after.ReleaseStatus ?? "",
                OldRemoteUpdatedAt = before.RemoteUpdatedAt ?? "",
                NewRemoteUpdatedAt = after.RemoteUpdatedAt ?? ""
            });
            SaveStateLocked();
        }
    }

    private void EnsureInitialized()
    {
        if (_initialized) return;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        _state = LoadState();
        if (_state.LocalEncounterParserVersion < 2)
        {
            _state.LocalAvatarEncounters.Clear();
            _state.LocalEncounterParserVersion = 2;
            SaveStateLocked();
        }
        else if (!File.Exists(_path)) SaveStateLocked();
        _initialized = true;
    }

    private PersistedState LoadState()
    {
        try
        {
            if (File.Exists(_path))
            {
                var loaded = JsonSerializer.Deserialize<PersistedState>(File.ReadAllText(_path), ProgramJson.Options);
                if (loaded is not null)
                {
                    loaded.SyncRuns ??= [];
                    loaded.SyncActions ??= [];
                    loaded.SyncConflicts ??= [];
                    loaded.MetadataHistory ??= [];
                    loaded.LocalAvatarEncounters = new Dictionary<string, LocalEncounterState>(loaded.LocalAvatarEncounters ?? new(), StringComparer.OrdinalIgnoreCase);
                    return loaded;
                }
            }
        }
        catch { }
        return new PersistedState();
    }

    private void SaveStateLocked()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = $"{_path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(_state, ProgramJson.Options));
        File.Move(temporary, _path, true);
    }

    private List<SyncActionState> LatestActions() => _state.SyncActions
        .GroupBy(x => x.ActionId ?? "", StringComparer.OrdinalIgnoreCase)
        .Select(group => group.OrderByDescending(x => x.Sequence).First())
        .ToList();

    private long NextSequence() => ++_state.NextSequence;
    private static DateTimeOffset ParseTimestamp(string value) => DateTimeOffset.TryParse(value, out var parsed) ? parsed : DateTimeOffset.MinValue;
    private static bool IsLater(string candidate, string current) => ParseTimestamp(candidate ?? "") > ParseTimestamp(current ?? "");
    private static bool IsEarlier(string candidate, string current) => ParseTimestamp(candidate ?? "") < ParseTimestamp(current ?? "");

    private sealed class PersistedState
    {
        public long NextSequence { get; set; }
        public long NextConflictId { get; set; }
        public List<SyncRunState> SyncRuns { get; set; } = [];
        public List<SyncActionState> SyncActions { get; set; } = [];
        public List<SyncConflictState> SyncConflicts { get; set; } = [];
        public List<MetadataHistoryState> MetadataHistory { get; set; } = [];
        public Dictionary<string, LocalEncounterState> LocalAvatarEncounters { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public int LocalEncounterParserVersion { get; set; }
    }

    private sealed class SyncRunState { public long Sequence { get; set; } public string Timestamp { get; set; } = ""; public bool Succeeded { get; set; } public string Summary { get; set; } = ""; public string Error { get; set; } = ""; }
    private sealed class SyncActionState { public long Sequence { get; set; } public string ActionId { get; set; } = ""; public string Timestamp { get; set; } = ""; public string Kind { get; set; } = ""; public string Label { get; set; } = ""; public string Status { get; set; } = ""; public int Attempt { get; set; } public string Error { get; set; } = ""; public string Payload { get; set; } = ""; }
    private sealed class SyncConflictState { public long Id { get; set; } public string DetectedAt { get; set; } = ""; public string Kind { get; set; } = ""; public string GroupId { get; set; } = ""; public string GroupName { get; set; } = ""; public string AvatarId { get; set; } = ""; public string AvatarName { get; set; } = ""; public string Detail { get; set; } = ""; public bool Resolved { get; set; } }
    private sealed class MetadataHistoryState { public long Sequence { get; set; } public string ChangedAt { get; set; } = ""; public string AvatarId { get; set; } = ""; public string ChangeType { get; set; } = ""; public string OldName { get; set; } = ""; public string NewName { get; set; } = ""; public string OldAuthor { get; set; } = ""; public string NewAuthor { get; set; } = ""; public string OldStatus { get; set; } = ""; public string NewStatus { get; set; } = ""; public string OldRemoteUpdatedAt { get; set; } = ""; public string NewRemoteUpdatedAt { get; set; } = ""; }
    private sealed class LocalEncounterState { public string AvatarId { get; set; } = ""; public string AvatarName { get; set; } = ""; public string UserId { get; set; } = ""; public string DisplayName { get; set; } = ""; public string FirstSeen { get; set; } = ""; public string LastSeen { get; set; } = ""; public string WorldName { get; set; } = ""; public string Location { get; set; } = ""; public string WorldId { get; set; } = ""; public string LogFile { get; set; } = ""; public int SeenCount { get; set; } }
}

internal sealed class BackgroundStore
{
    private readonly string _directory = AppPaths.BackgroundDirectory;
    private static readonly string[] BackgroundExtensions = [".png", ".jpg", ".jpeg", ".webp", ".gif", ".mp4", ".webm", ".mov", ".m4v", ".avi", ".mkv"];
    public BackgroundInfoResult GetBackgroundInfo(string groupId = "", string groupName = "")
    {
        CleanupEmptyGroupBackgroundFolders();
        var globalFolder = Folder("");
        var globalCount = BackgroundFiles(globalFolder).Count();
        var groupFolder = "";
        var groupCount = 0;
        if (!string.IsNullOrWhiteSpace(groupId))
        {
            groupFolder = ExistingGroupBackgroundPath(groupId, groupName, migrate: true) ?? "";
            if (!string.IsNullOrWhiteSpace(groupFolder)) groupCount = BackgroundFiles(groupFolder).Count();
        }
        var source = groupCount > 0 ? "group" : "global";
        var folder = source == "group" ? groupFolder : globalFolder;
        return new BackgroundInfoResult(groupCount, globalCount, folder, source);
    }
    public BackgroundResult GetBackground(string groupId = "", string groupName = "")
    {
        CleanupEmptyGroupBackgroundFolders();
        var folder = string.IsNullOrWhiteSpace(groupId)
            ? Folder("")
            : ExistingGroupBackgroundPath(groupId, groupName, migrate: true);
        var paths = string.IsNullOrWhiteSpace(folder) ? [] : BackgroundFiles(folder).ToList();
        var source = string.IsNullOrWhiteSpace(groupId) ? "global" : "group";
        if (paths.Count == 0 && !string.IsNullOrWhiteSpace(groupId))
        {
            folder = Folder("");
            paths = BackgroundFiles(folder).ToList();
            source = "global";
        }
        if (paths.Count == 0) return new BackgroundResult("", folder ?? "", "", "", "", source);
        var path = paths[Random.Shared.Next(paths.Count)];
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var mime = GetMimeType(ext);
        var mediaType = IsVideoExtension(ext) ? "video" : "image";
        return new BackgroundResult($"data:{mime};base64,{Convert.ToBase64String(File.ReadAllBytes(path))}", folder ?? "", mediaType, mime, Path.GetFileName(path), source);
    }
    public string Folder(string groupId = "", string groupName = "")
    {
        var folder = string.IsNullOrWhiteSpace(groupId) ? _directory : GroupBackgroundPath(groupId, groupName, migrate: true);
        Directory.CreateDirectory(folder);
        return folder;
    }
    public BackgroundImportResult Import(string groupId = "", string groupName = "")
    {
        var target = Folder(groupId, groupName);
        var selected = PickBackgroundFiles();
        if (selected.Count == 0) return new BackgroundImportResult(0, 0, target);

        var imported = 0;
        var skipped = 0;
        foreach (var source in selected)
        {
            if (!IsBackgroundMedia(source))
            {
                skipped++;
                continue;
            }
            var targetPath = UniqueFilePath(target, Path.GetFileName(source));
            File.Copy(source, targetPath);
            imported++;
        }
        return new BackgroundImportResult(imported, skipped, target);
    }
    public BackgroundImportResult Clear(string groupId = "", string groupName = "")
    {
        var folder = string.IsNullOrWhiteSpace(groupId)
            ? Folder("")
            : ExistingGroupBackgroundPath(groupId, groupName, migrate: false) ?? DesiredGroupBackgroundPath(groupId, groupName);
        var removed = 0;
        foreach (var file in BackgroundFiles(folder).ToList())
        {
            File.Delete(file);
            removed++;
        }
        if (!string.IsNullOrWhiteSpace(groupId) && Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
        {
            Directory.Delete(folder);
        }
        return new BackgroundImportResult(removed, 0, folder);
    }
    public static bool HasGroupBackgroundStatic(string groupId, string groupName = "") => GroupBackgroundPaths(groupId, groupName).Any(path => BackgroundFiles(path).Any());
    public static bool HasGroupBackground(string groupId, string groupName = "") => HasGroupBackgroundStatic(groupId, groupName);
    public static bool MoveGroupBackground(string groupId, string oldGroupName, string newGroupName)
    {
        var source = GroupBackgroundPaths(groupId, oldGroupName).FirstOrDefault(path => BackgroundFiles(path).Any()) ?? GroupBackgroundPath(groupId, oldGroupName, migrate: false);
        if (!BackgroundFiles(source).Any()) return false;
        var target = DesiredGroupBackgroundPath(groupId, newGroupName);
        if (source.Equals(target, StringComparison.OrdinalIgnoreCase)) return true;
        Directory.CreateDirectory(AppPaths.GroupBackgroundDirectory);
        if (Directory.Exists(target))
        {
            CopyFiles(source, target, true);
            Directory.Delete(source, true);
        }
        else
        {
            Directory.Move(source, target);
        }
        return true;
    }
    public static void DeleteGroupBackground(string groupId, string groupName = "")
    {
        foreach (var folder in GroupBackgroundPaths(groupId, groupName).Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
        {
            Directory.Delete(folder, true);
        }
    }
    public static bool CopyGroupBackground(string sourceGroupId, string targetGroupId, string sourceGroupName = "", string targetGroupName = "")
    {
        var source = GroupBackgroundPath(sourceGroupId, sourceGroupName, migrate: false);
        if (!BackgroundFiles(source).Any()) return false;
        CopyDirectory(source, DesiredGroupBackgroundPath(targetGroupId, targetGroupName), true);
        return true;
    }
    public static void CopyGroupBackgroundToBackup(string groupId, string groupName, string backupJsonPath)
    {
        var source = GroupBackgroundPath(groupId, groupName, migrate: false);
        if (!BackgroundFiles(source).Any()) return;
        CopyDirectory(source, BackupBackgroundPath(backupJsonPath), true);
    }
    public static bool RestoreGroupBackground(string backupJsonPath, string targetGroupId, string targetGroupName = "")
    {
        var source = BackupBackgroundPath(backupJsonPath);
        if (!BackgroundFiles(source).Any()) return false;
        CopyDirectory(source, DesiredGroupBackgroundPath(targetGroupId, targetGroupName), true);
        return true;
    }
    public static bool CopyImportedGroupBackground(string relativeFolder, string targetGroupId, string targetGroupName = "")
    {
        if (string.IsNullOrWhiteSpace(relativeFolder)) return false;
        var source = Path.GetFullPath(Path.Combine(AppPaths.RootDirectory, relativeFolder));
        if (!source.StartsWith(Path.GetFullPath(AppPaths.BackgroundDirectory), StringComparison.OrdinalIgnoreCase)) return false;
        if (!BackgroundFiles(source).Any()) return false;
        CopyDirectory(source, DesiredGroupBackgroundPath(targetGroupId, targetGroupName), true);
        return true;
    }
    private static List<string> PickBackgroundFiles()
    {
        List<string> files = [];
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var dialog = new OpenFileDialog
                {
                    Title = "Add Backgrounds",
                    Filter = "Background media|*.png;*.jpg;*.jpeg;*.webp;*.gif;*.mp4;*.webm;*.mov;*.m4v;*.avi;*.mkv|All files|*.*",
                    Multiselect = true,
                    CheckFileExists = true
                };
                if (dialog.ShowDialog() == DialogResult.OK) files = dialog.FileNames.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw error;
        return files;
    }
    private static IEnumerable<string> BackgroundFiles(string folder) =>
        !string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder) ? Directory.EnumerateFiles(folder).Where(IsBackgroundMedia) : [];
    private static bool IsBackgroundMedia(string path) => BackgroundExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
    private static bool IsVideoExtension(string ext) => ext is ".mp4" or ".webm" or ".mov" or ".m4v" or ".avi" or ".mkv";
    private static string? ExistingGroupBackgroundPath(string groupId, string groupName = "", bool migrate = false)
    {
        var existing = GroupBackgroundPaths(groupId, groupName).FirstOrDefault(path => BackgroundFiles(path).Any());
        if (existing is null) return null;
        var desired = DesiredGroupBackgroundPath(groupId, groupName);
        if (!migrate || existing.Equals(desired, StringComparison.OrdinalIgnoreCase)) return existing;
        Directory.CreateDirectory(AppPaths.GroupBackgroundDirectory);
        if (Directory.Exists(desired))
        {
            CopyFiles(existing, desired, true);
            if (!Directory.EnumerateFileSystemEntries(existing).Any()) Directory.Delete(existing, true);
        }
        else
        {
            Directory.Move(existing, desired);
        }
        return desired;
    }
    private static string GroupBackgroundPath(string groupId, string groupName = "", bool migrate = false)
    {
        var existingWithMedia = ExistingGroupBackgroundPath(groupId, groupName, migrate);
        if (!string.IsNullOrWhiteSpace(existingWithMedia)) return existingWithMedia;
        var paths = GroupBackgroundPaths(groupId, groupName).ToList();
        var existing = paths.FirstOrDefault(Directory.Exists);
        var desired = DesiredGroupBackgroundPath(groupId, groupName);
        if (migrate && existing is not null && !existing.Equals(desired, StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(AppPaths.GroupBackgroundDirectory);
            if (Directory.Exists(desired))
            {
                CopyFiles(existing, desired, true);
                Directory.Delete(existing, true);
            }
            else
            {
                Directory.Move(existing, desired);
            }
            return desired;
        }
        return existing ?? desired;
    }
    private static IEnumerable<string> GroupBackgroundPaths(string groupId, string groupName = "")
    {
        if (string.IsNullOrWhiteSpace(groupId)) yield break;
        var safeId = SafePathSegment(groupId);
        var desired = DesiredGroupBackgroundPath(groupId, groupName);
        yield return desired;
        yield return Path.Combine(AppPaths.GroupBackgroundDirectory, safeId);
        if (!Directory.Exists(AppPaths.GroupBackgroundDirectory)) yield break;
        foreach (var folder in Directory.EnumerateDirectories(AppPaths.GroupBackgroundDirectory))
        {
            var name = Path.GetFileName(folder);
            if (name.Equals(safeId, StringComparison.OrdinalIgnoreCase) || name.EndsWith($" - {safeId}", StringComparison.OrdinalIgnoreCase))
            {
                yield return folder;
            }
        }
    }
    private static string DesiredGroupBackgroundPath(string groupId, string groupName = "") =>
        Path.Combine(AppPaths.GroupBackgroundDirectory, $"{SafePathSegment(string.IsNullOrWhiteSpace(groupName) ? "Group" : groupName)} - {SafePathSegment(groupId)}");
    private static void CleanupEmptyGroupBackgroundFolders()
    {
        if (!Directory.Exists(AppPaths.GroupBackgroundDirectory)) return;
        foreach (var folder in Directory.EnumerateDirectories(AppPaths.GroupBackgroundDirectory).ToList())
        {
            if (!Directory.Exists(folder)) continue;
            if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder, true);
        }
    }
    private static string BackupBackgroundPath(string backupJsonPath) => Path.Combine(Path.GetDirectoryName(backupJsonPath)!, $"{Path.GetFileNameWithoutExtension(backupJsonPath)}.background");
    private static string UniqueFilePath(string folder, string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        var target = Path.Combine(folder, fileName);
        for (var i = 2; File.Exists(target); i++) target = Path.Combine(folder, $"{name} {i}{extension}");
        return target;
    }
    private static void CopyDirectory(string source, string target, bool overwrite)
    {
        if (Directory.Exists(target)) Directory.Delete(target, true);
        Directory.CreateDirectory(target);
        CopyFiles(source, target, overwrite);
    }
    private static void CopyFiles(string source, string target, bool overwrite)
    {
        Directory.CreateDirectory(target);
        foreach (var file in BackgroundFiles(source))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite);
        }
    }
    private static string SafePathSegment(string value)
    {
        var safe = string.Join("_", value.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries)).Trim();
        return string.IsNullOrWhiteSpace(safe) ? "group" : safe;
    }
    private static string GetMimeType(string ext) => ext switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".mp4" or ".m4v" => "video/mp4",
        ".webm" => "video/webm",
        ".mov" => "video/quicktime",
        ".avi" => "video/x-msvideo",
        ".mkv" => "video/x-matroska",
        _ => "image/png"
    };
}

internal static class VrChatLogWatcher
{
    private static readonly string LogDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "AppData",
        "LocalLow",
        "VRChat",
        "VRChat");
    public static string LogDirectoryPath => LogDirectory;
    private static readonly System.Text.RegularExpressions.Regex AvatarIdRegex = new(@"avtr_[0-9a-fA-F-]{36}", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex JoinedPlayerRegex = new(@"\[Behaviour\]\s+OnPlayerJoined\s+(?<name>.+?)(?:\s+\((?<id>usr_[0-9a-fA-F-]{8}-[0-9a-fA-F-]{4}-[0-9a-fA-F-]{4}-[0-9a-fA-F-]{4}-[0-9a-fA-F-]{12})\))?\s*$", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private static readonly System.Text.RegularExpressions.Regex LeftPlayerRegex = new(@"\[Behaviour\]\s+OnPlayerLeft\s+(?<name>.+?)(?:\s+\((?<id>usr_[0-9a-fA-F-]{8}-[0-9a-fA-F-]{4}-[0-9a-fA-F-]{4}-[0-9a-fA-F-]{4}-[0-9a-fA-F-]{12})\))?\s*$", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private static readonly System.Text.RegularExpressions.Regex AvatarSwitchRegex = new(@"\[Behaviour\]\s+Switching\s+(?<name>.+?)\s+to avatar\s+(?<avatar>.+?)\s*$", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private sealed record HistoricalAvatarSwitch(string Name, string AvatarName, string Timestamp, string Room, string Location, int LineNumber);
    private sealed record HistoricalAvatarId(string AvatarId, int LineNumber);
    private sealed record HistoricalAvatarDownload(bool IsRemote, int LineNumber);

    public static DiagnosticItem Diagnostic()
    {
        var log = LatestLogPath();
        if (string.IsNullOrWhiteSpace(log)) return new DiagnosticItem("VRChat Log Watcher", "Not found", "No VRChat output log was found.", "warning");
        return new DiagnosticItem("VRChat Log Watcher", "Active", $"{Path.GetFileName(log)} - {File.GetLastWriteTime(log):g}", "ok");
    }
    public static EncounterHistoryResult EncounterHistory(EncounterHistoryInput input)
    {
        var userId = input.UserId?.Trim() ?? "";
        var displayName = input.DisplayName?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(userId) && string.IsNullOrWhiteSpace(displayName)) return new EncounterHistoryResult([]);
        if (!Directory.Exists(LogDirectory)) return new EncounterHistoryResult([]);
        var files = Directory.EnumerateFiles(LogDirectory, "output_log*.txt", SearchOption.TopDirectoryOnly)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .Take(40)
            .Reverse()
            .ToList();
        var items = new List<EncounterHistoryItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            var room = "";
            var location = "";
            foreach (var line in ReadAllLines(file))
            {
                var timestamp = line.Length >= 19 ? line[..19] : "";
                var entering = line.IndexOf("[Behaviour] Entering Room:", StringComparison.OrdinalIgnoreCase);
                if (entering >= 0) room = line[(entering + "[Behaviour] Entering Room:".Length)..].Trim();
                var joining = line.IndexOf("[Behaviour] Joining ", StringComparison.OrdinalIgnoreCase);
                if (joining >= 0 && !line.Contains("Joining or Creating Room:", StringComparison.OrdinalIgnoreCase)) location = line[(joining + "[Behaviour] Joining ".Length)..].Trim();

                var match = JoinedPlayerRegex.Match(line);
                var action = "Joined";
                if (!match.Success)
                {
                    match = LeftPlayerRegex.Match(line);
                    action = "Left";
                }
                if (!match.Success) continue;
                var name = match.Groups["name"].Value.Trim();
                var id = match.Groups["id"].Value.Trim();
                var idMatches = !string.IsNullOrWhiteSpace(userId) && id.Equals(userId, StringComparison.OrdinalIgnoreCase);
                var nameMatches = !string.IsNullOrWhiteSpace(displayName) && name.Equals(displayName, StringComparison.OrdinalIgnoreCase);
                if (!idMatches && !nameMatches) continue;
                var key = $"{timestamp}|{id}|{room}|{location}|{action}";
                if (!seen.Add(key)) continue;
                items.Add(new EncounterHistoryItem(timestamp, action, name, id, room, location, Path.GetFileName(file)));
            }
        }
        return new EncounterHistoryResult(items.OrderByDescending(x => x.Timestamp).Take(25).ToList());
    }
    public static PlayerActivityLogResult PlayerActivityLog(PlayerActivityLogInput input)
    {
        if (!Directory.Exists(LogDirectory)) return new PlayerActivityLogResult([]);
        var limit = Math.Clamp(input.Limit <= 0 ? 250 : input.Limit, 1, 1000);
        var files = Directory.EnumerateFiles(LogDirectory, "output_log*.txt", SearchOption.TopDirectoryOnly)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .Take(60)
            .Reverse()
            .ToList();
        var items = new List<PlayerActivityLogItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            var room = "";
            var location = "";
            foreach (var line in ReadAllLines(file))
            {
                var timestamp = line.Length >= 19 ? line[..19] : "";
                var entering = line.IndexOf("[Behaviour] Entering Room:", StringComparison.OrdinalIgnoreCase);
                if (entering >= 0) room = line[(entering + "[Behaviour] Entering Room:".Length)..].Trim();
                var joining = line.IndexOf("[Behaviour] Joining ", StringComparison.OrdinalIgnoreCase);
                if (joining >= 0 && !line.Contains("Joining or Creating Room:", StringComparison.OrdinalIgnoreCase)) location = line[(joining + "[Behaviour] Joining ".Length)..].Trim();

                var match = JoinedPlayerRegex.Match(line);
                var action = "Player joined";
                if (!match.Success)
                {
                    match = LeftPlayerRegex.Match(line);
                    action = "Player left";
                }
                if (!match.Success) continue;
                var name = match.Groups["name"].Value.Trim();
                var id = match.Groups["id"].Value.Trim();
                if (string.IsNullOrWhiteSpace(id) || name.StartsWith(":", StringComparison.Ordinal)) continue;
                var key = $"{timestamp}|{action}|{id}|{room}|{location}";
                if (!seen.Add(key)) continue;
                items.Add(new PlayerActivityLogItem(timestamp, action, name, id, room, location, WorldIdFromLocation(location), Path.GetFileName(file)));
            }
        }
        return new PlayerActivityLogResult(items.OrderByDescending(x => x.Timestamp).Take(limit).ToList());
    }

    public static List<LocalAvatarEncounter> RecentAvatarEncounters(int limit = 2000)
    {
        if (!Directory.Exists(LogDirectory)) return [];
        var encounters = new List<LocalAvatarEncounter>();
        foreach (var file in Directory.EnumerateFiles(LogDirectory, "output_log*.txt", SearchOption.TopDirectoryOnly).OrderByDescending(File.GetLastWriteTimeUtc).Take(60).Reverse())
        {
            var users = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var pending = new List<HistoricalAvatarSwitch>();
            var analyses = new List<HistoricalAvatarId>();
            var downloads = new List<HistoricalAvatarDownload>();
            var room = "";
            var location = "";
            var lineNumber = 0;
            foreach (var line in ReadAllLines(file))
            {
                lineNumber++;
                downloads.RemoveAll(item => lineNumber - item.LineNumber > 24);
                var timestamp = line.Length >= 19 ? line[..19] : "";
                var entering = line.IndexOf("[Behaviour] Entering Room:", StringComparison.OrdinalIgnoreCase);
                if (entering >= 0) room = line[(entering + "[Behaviour] Entering Room:".Length)..].Trim();
                var joining = line.IndexOf("[Behaviour] Joining ", StringComparison.OrdinalIgnoreCase);
                if (joining >= 0 && !line.Contains("Joining or Creating Room:", StringComparison.OrdinalIgnoreCase)) location = line[(joining + "[Behaviour] Joining ".Length)..].Trim();
                var joined = JoinedPlayerRegex.Match(line);
                if (joined.Success)
                {
                    var name = joined.Groups["name"].Value.Trim();
                    var id = joined.Groups["id"].Value.Trim();
                    if (!string.IsNullOrWhiteSpace(id)) users[name] = id;
                }
                var switching = AvatarSwitchRegex.Match(line);
                if (switching.Success) pending.Add(new HistoricalAvatarSwitch(switching.Groups["name"].Value.Trim(), switching.Groups["avatar"].Value.Trim(), timestamp, room, location, lineNumber));
                var analysis = Regex.Match(line, @"Analysis complete.*?(?<id>avtr_[0-9a-fA-F-]{36})", RegexOptions.IgnoreCase);
                if (analysis.Success) analyses.Add(new HistoricalAvatarId(analysis.Groups["id"].Value, lineNumber));
                var download = Regex.Match(line, @"Download for avatar\s*\(Worn:(?<worn>[01])", RegexOptions.IgnoreCase);
                if (download.Success) downloads.Add(new HistoricalAvatarDownload(download.Groups["worn"].Value == "0", lineNumber));
                var unpack = Regex.Match(line, @"Unpacking Avatar\s*\((?<name>.+?)(?:\s+by\s+.*)?\)\s*$", RegexOptions.IgnoreCase);
                if (!unpack.Success || downloads.Count == 0) continue;
                var isRemote = downloads[^1].IsRemote;
                downloads.RemoveAt(downloads.Count - 1);
                if (!isRemote) continue;
                var avatarName = unpack.Groups["name"].Value.Trim();
                var pendingIndex = pending.FindLastIndex(x => string.Equals(x.AvatarName, avatarName, StringComparison.OrdinalIgnoreCase) && lineNumber - x.LineNumber <= 120);
                if (pendingIndex < 0) pendingIndex = pending.FindLastIndex(x => lineNumber - x.LineNumber <= 120);
                if (pendingIndex < 0) continue;
                var switchItem = pending[pendingIndex];
                pending.RemoveAt(pendingIndex);
                var candidate = analyses.LastOrDefault(x => x.LineNumber >= switchItem.LineNumber && x.LineNumber <= lineNumber && lineNumber - x.LineNumber <= 120);
                if (candidate is not null) analyses.Remove(candidate);
                users.TryGetValue(switchItem.Name, out var userId);
                encounters.Add(new LocalAvatarEncounter(candidate?.AvatarId ?? "", switchItem.AvatarName, userId ?? "", switchItem.Name, switchItem.Timestamp, switchItem.Room, switchItem.Location, WorldIdFromLocation(switchItem.Location), Path.GetFileName(file)));
            }
        }
        return encounters.OrderByDescending(x => x.Timestamp).Take(Math.Clamp(limit, 1, 5000)).ToList();
    }
    public static LatestWorldLocationResult LatestWorldLocation()
    {
        if (!IsVrChatRunning()) return new LatestWorldLocationResult(false, "", "", "", "", "VRChat is not running.");
        var log = LatestLogPath();
        if (string.IsNullOrWhiteSpace(log)) return new LatestWorldLocationResult(false, "", "", "", "", "No VRChat log found.");
        var room = "";
        var location = "";
        var timestamp = "";
        foreach (var line in ReadTailLines(log, 2500))
        {
            var lineTime = line.Length >= 19 ? line[..19] : "";
            var entering = line.IndexOf("[Behaviour] Entering Room:", StringComparison.OrdinalIgnoreCase);
            if (entering >= 0)
            {
                room = line[(entering + "[Behaviour] Entering Room:".Length)..].Trim();
                if (!string.IsNullOrWhiteSpace(lineTime)) timestamp = lineTime;
            }
            var joining = line.IndexOf("[Behaviour] Joining ", StringComparison.OrdinalIgnoreCase);
            if (joining >= 0 && !line.Contains("Joining or Creating Room:", StringComparison.OrdinalIgnoreCase))
            {
                location = line[(joining + "[Behaviour] Joining ".Length)..].Trim();
                if (!string.IsNullOrWhiteSpace(lineTime)) timestamp = lineTime;
            }
            if ((line.Contains("OnLeftRoom", StringComparison.OrdinalIgnoreCase) || line.Contains("Left Room", StringComparison.OrdinalIgnoreCase)) && !string.IsNullOrWhiteSpace(lineTime))
            {
                timestamp = lineTime;
            }
        }
        var worldId = WorldIdFromLocation(location);
        var found = !string.IsNullOrWhiteSpace(room) || !string.IsNullOrWhiteSpace(worldId) || !string.IsNullOrWhiteSpace(location);
        return new LatestWorldLocationResult(found, room, location, worldId, timestamp, found ? "" : "No recent world location found in the VRChat log.");
    }
    private static string WorldIdFromLocation(string location)
    {
        var value = location?.Trim() ?? "";
        if (!value.StartsWith("wrld_", StringComparison.OrdinalIgnoreCase)) return "";
        var colon = value.IndexOf(':');
        return colon > 0 ? value[..colon] : value;
    }
    public static bool IsVrChatRunning()
    {
        try { return Process.GetProcessesByName("VRChat").Any(); }
        catch { return false; }
    }
    public static bool IsVrChatReady(long launchedAt)
    {
        if (!IsVrChatRunning()) return false;
        var log = LatestLogPath();
        if (string.IsNullOrWhiteSpace(log)) return false;

        // Ignore a previous session's log.  The client creates a fresh output
        // log on launch, so its creation time is a reliable session boundary.
        if (launchedAt > 0)
        {
            var launchTime = DateTimeOffset.FromUnixTimeMilliseconds(launchedAt).UtcDateTime;
            if (File.GetCreationTimeUtc(log) < launchTime.AddSeconds(-5)) return false;
        }

        // This is the first definitive client-ready signal: authentication has
        // completed and the Photon connection is established.  A world does not
        // need to be loaded yet for VRChat to receive a self-invite.
        return ReadTailLines(log, 2500).Any(line =>
            line.Contains("OnConnectedToMaster", StringComparison.OrdinalIgnoreCase)
            || line.Contains("Connected to master", StringComparison.OrdinalIgnoreCase));
    }
    public static WorldVisitHistoryResult WorldVisitHistory(WorldVisitHistoryInput input)
    {
        var worldId = input.WorldId?.Trim() ?? "";
        var instanceId = input.InstanceId?.Trim() ?? "";
        var targetLocation = input.Location?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(worldId) && targetLocation.StartsWith("wrld_", StringComparison.OrdinalIgnoreCase))
        {
            var colon = targetLocation.IndexOf(':');
            worldId = colon > 0 ? targetLocation[..colon] : targetLocation;
        }
        if (string.IsNullOrWhiteSpace(instanceId) && targetLocation.Contains(':'))
        {
            instanceId = targetLocation[(targetLocation.IndexOf(':') + 1)..];
        }
        if (string.IsNullOrWhiteSpace(worldId) && string.IsNullOrWhiteSpace(instanceId)) return new WorldVisitHistoryResult([]);
        if (!Directory.Exists(LogDirectory)) return new WorldVisitHistoryResult([]);

        var files = Directory.EnumerateFiles(LogDirectory, "output_log*.txt", SearchOption.TopDirectoryOnly)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .Take(50)
            .Reverse()
            .ToList();
        var items = new List<WorldVisitHistoryItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            var currentLocation = "";
            var room = "";
            foreach (var line in ReadAllLines(file))
            {
                var timestamp = line.Length >= 19 ? line[..19] : "";
                var entering = line.IndexOf("[Behaviour] Entering Room:", StringComparison.OrdinalIgnoreCase);
                if (entering >= 0) room = line[(entering + "[Behaviour] Entering Room:".Length)..].Trim();
                var joining = line.IndexOf("[Behaviour] Joining ", StringComparison.OrdinalIgnoreCase);
                if (joining >= 0 && !line.Contains("Joining or Creating Room:", StringComparison.OrdinalIgnoreCase))
                {
                    currentLocation = line[(joining + "[Behaviour] Joining ".Length)..].Trim();
                    if (LocationMatches(currentLocation, worldId, instanceId))
                    {
                        var key = $"{timestamp}|Joined|{currentLocation}";
                        if (seen.Add(key)) items.Add(new WorldVisitHistoryItem(timestamp, "Joined", room, currentLocation, Path.GetFileName(file)));
                    }
                }
                if ((line.Contains("OnLeftRoom", StringComparison.OrdinalIgnoreCase) || line.Contains("Left Room", StringComparison.OrdinalIgnoreCase)) && LocationMatches(currentLocation, worldId, instanceId))
                {
                    var key = $"{timestamp}|Left|{currentLocation}";
                    if (seen.Add(key)) items.Add(new WorldVisitHistoryItem(timestamp, "Left", room, currentLocation, Path.GetFileName(file)));
                }
            }
        }
        // Keep enough history for the UI to recover a recent leave marker even
        // when the same world has been visited repeatedly in one session.
        return new WorldVisitHistoryResult(items.OrderByDescending(x => x.Timestamp).Take(100).ToList());
    }
    public static List<LatestWorldLocationResult> RecentWorldLocations(int limit = 30)
    {
        limit = Math.Clamp(limit <= 0 ? 30 : limit, 1, 100);
        if (!Directory.Exists(LogDirectory)) return [];
        var files = Directory.EnumerateFiles(LogDirectory, "output_log*.txt", SearchOption.TopDirectoryOnly)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .Take(50)
            .Reverse()
            .ToList();
        var items = new List<LatestWorldLocationResult>();
        foreach (var file in files)
        {
            var room = "";
            foreach (var line in ReadAllLines(file))
            {
                var timestamp = line.Length >= 19 ? line[..19] : "";
                var entering = line.IndexOf("[Behaviour] Entering Room:", StringComparison.OrdinalIgnoreCase);
                if (entering >= 0) room = line[(entering + "[Behaviour] Entering Room:".Length)..].Trim();
                var joining = line.IndexOf("[Behaviour] Joining ", StringComparison.OrdinalIgnoreCase);
                if (joining < 0 || line.Contains("Joining or Creating Room:", StringComparison.OrdinalIgnoreCase)) continue;
                var location = line[(joining + "[Behaviour] Joining ".Length)..].Trim();
                var worldId = WorldIdFromLocation(location);
                if (string.IsNullOrWhiteSpace(worldId)) continue;
                items.Add(new LatestWorldLocationResult(true, room, location, worldId, timestamp, ""));
            }
        }
        return items
            .OrderByDescending(x => x.Timestamp)
            .GroupBy(x => x.WorldId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .Take(limit)
            .ToList();
    }
    private static bool LocationMatches(string location, string worldId, string instanceId)
    {
        if (string.IsNullOrWhiteSpace(location)) return false;
        if (!string.IsNullOrWhiteSpace(instanceId) && location.Contains(instanceId, StringComparison.OrdinalIgnoreCase)) return true;
        return !string.IsNullOrWhiteSpace(worldId) && location.StartsWith(worldId, StringComparison.OrdinalIgnoreCase);
    }

    private static string LatestLogPath()
    {
        if (!Directory.Exists(LogDirectory)) return "";
        return Directory.EnumerateFiles(LogDirectory, "output_log*.txt", SearchOption.TopDirectoryOnly)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault() ?? "";
    }

    private static List<string> ReadTailLines(string path, int maxLines)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = Math.Max(0, stream.Length - 1024 * 1024);
            stream.Position = start;
            using var reader = new StreamReader(stream, Encoding.UTF8, true);
            if (start > 0) reader.ReadLine();
            var lines = new Queue<string>();
            while (reader.ReadLine() is { } line)
            {
                lines.Enqueue(line);
                while (lines.Count > maxLines) lines.Dequeue();
            }
            return lines.ToList();
        }
        catch
        {
            return [];
        }
    }

    private static List<string> ReadAllLines(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, true);
            var lines = new List<string>();
            while (reader.ReadLine() is { } line) lines.Add(line);
            return lines;
        }
        catch
        {
            return [];
        }
    }
}

internal static class Diagnostics
{
    public static async Task<DiagnosticsResult> GetAsync(VrChatClient vrchat, AvatarDatabaseClient database, AppUpdateClient updater)
    {
        var items = new List<DiagnosticItem>();
        var session = await vrchat.GetSessionAsync();
        items.Add(session.IsLoggedIn && session.User is not null
            ? new DiagnosticItem("VRChat Login", "Signed in", session.User.DisplayName, "ok")
            : new DiagnosticItem("VRChat Login", session.RequiresTwoFactor ? "Two-factor required" : "Signed out", "VRChat API features need login.", "warning"));
        items.Add(VrChatLogWatcher.Diagnostic());

        try
        {
            var pas = await database.GetPasUpdateStatusAsync();
            var status = pas.HasUpdate ? "Update available" : pas.HasLocalFile ? "Ready" : "Not cached";
            var level = pas.HasUpdate ? "warning" : pas.HasLocalFile ? "ok" : "warning";
            items.Add(new DiagnosticItem("Prismic PAS", status, pas.Message, level));
        }
        catch (Exception ex)
        {
            items.Add(new DiagnosticItem("Prismic PAS", "Check failed", ex.Message, "error"));
        }

        try
        {
            var update = await updater.CheckAsync();
            items.Add(update.UpdateAvailable
                ? new DiagnosticItem("GitHub Updater", "Update available", $"{update.CurrentVersion} -> {update.LatestVersion}", "warning")
                : new DiagnosticItem("GitHub Updater", "Ready", $"Current version {update.CurrentVersion}", "ok"));
        }
        catch (Exception ex)
        {
            items.Add(new DiagnosticItem("GitHub Updater", "Check failed", ex.Message, "error"));
        }

        items.AddRange(database.SourceDiagnostics());
        return new DiagnosticsResult(items);
    }
}

internal sealed class VrChatLiveLogWatcher : IDisposable
{
    private sealed class LogState
    {
        public long Position;
        public string RoomName = "";
        public string Location = "";
        public Dictionary<string, string> UserIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<PendingAvatarSwitch> PendingAvatarSwitches { get; } = [];
        public List<PendingAvatarDownload> PendingAvatarDownloads { get; } = [];
        public List<LiveAvatarIdCandidate> AvatarIdCandidates { get; } = [];
        public PendingAvatarSwitch? PendingLocalAvatar { get; set; }
        public int LineNumber;
        public int RoomClearCountdown;

        public void ResetParserState()
        {
            RoomName = "";
            Location = "";
            UserIds.Clear();
            PendingAvatarSwitches.Clear();
            PendingAvatarDownloads.Clear();
            AvatarIdCandidates.Clear();
            PendingLocalAvatar = null;
            LineNumber = 0;
            RoomClearCountdown = 0;
        }
    }

    private sealed record PendingAvatarSwitch(string DisplayName, string AvatarName, string Timestamp, string RoomName, string Location, int LineNumber, int Remaining);
    private sealed record PendingAvatarDownload(bool IsRemote, int LineNumber);
    private sealed record LiveAvatarIdCandidate(string AvatarId, int LineNumber);

    private static readonly Regex AvatarIdRegex = new(@"avtr_[0-9a-fA-F-]{36}", RegexOptions.Compiled);
    private static readonly Regex JoinedPlayerRegex = new(@"\[Behaviour\]\s+OnPlayerJoined\s+(?<name>.+?)(?:\s+\((?<id>usr_[0-9a-fA-F-]{8}-[0-9a-fA-F-]{4}-[0-9a-fA-F-]{4}-[0-9a-fA-F-]{4}-[0-9a-fA-F]{12})\))?\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex LeftPlayerRegex = new(@"\[Behaviour\]\s+OnPlayerLeft\s+(?<name>.+?)(?:\s+\((?<id>usr_[0-9a-fA-F-]{8}-[0-9a-fA-F-]{4}-[0-9a-fA-F-]{4}-[0-9a-fA-F-]{4}-[0-9a-fA-F]{12})\))?\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AvatarSwitchRegex = new(@"\[Behaviour\]\s+Switching\s+(?<name>.+?)\s+to avatar\s+(?<avatar>.+?)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AvatarDownloadRegex = new(@"Download for avatar\s*\(Worn:(?<worn>[01])", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AvatarUnpackRegex = new(@"Unpacking Avatar\s*\((?<name>.+?)(?:\s+by\s+.*)?\)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AvatarAnalysisRegex = new(@"Analysis complete.*?(?<id>avtr_[0-9a-fA-F-]{36})", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly Action<VrChatLiveLogEvent> _onEvent;
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<string, LogState> _states = new(StringComparer.OrdinalIgnoreCase);
    private Task? _loop;
    private bool _baselineComplete;
    private bool _emitEvents = true;

    public VrChatLiveLogWatcher(Action<VrChatLiveLogEvent> onEvent)
    {
        _onEvent = onEvent ?? throw new ArgumentNullException(nameof(onEvent));
    }

    public void Start()
    {
        if (_loop is not null) return;
        _loop = Task.Run(RunAsync);
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _stop.Dispose();
    }

    private async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                Update();
            }
            catch
            {
                // VRChat can rotate or briefly lock its log while writing. The next
                // pass will retry without interrupting the rest of the app.
            }

            try { await Task.Delay(1000, _stop.Token); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void Update()
    {
        var directory = VrChatLogWatcher.LogDirectoryPath;
        if (!Directory.Exists(directory))
        {
            _baselineComplete = true;
            return;
        }

        var activeFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = Directory.EnumerateFiles(directory, "output_log*.txt", SearchOption.TopDirectoryOnly)
            .Select(path => new FileInfo(path))
            .OrderBy(file => file.CreationTimeUtc)
            .ToList();

        var baseline = !_baselineComplete;
        _emitEvents = !baseline;
        try
        {
            foreach (var file in files)
            {
                if (!file.Exists) continue;
                activeFiles.Add(file.FullName);
                if (!_states.TryGetValue(file.FullName, out var state))
                {
                    state = new LogState();
                    _states[file.FullName] = state;
                    if (baseline)
                    {
                        // Parse the existing log once to establish the current room,
                        // player IDs, and pending avatar correlations, but do not
                        // replay historical events into the live UI.
                        ParseAppendedLines(file, state);
                        continue;
                    }
                }

                file.Refresh();
                if (file.Length < state.Position)
                {
                    state.Position = 0;
                    state.ResetParserState();
                }
                if (file.Length == state.Position) continue;
                ParseAppendedLines(file, state);
            }
        }
        finally
        {
            _emitEvents = true;
        }

        foreach (var stale in _states.Keys.Where(path => !activeFiles.Contains(path)).ToList()) _states.Remove(stale);
        _baselineComplete = true;
    }

    private void ParseAppendedLines(FileInfo file, LogState state)
    {
        using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.SequentialScan);
        if (state.Position > stream.Length) state.Position = 0;
        stream.Position = state.Position;
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 65536, leaveOpen: true);
        while (reader.ReadLine() is { } line) ProcessLine(file.Name, line, state);
        state.Position = stream.Position;
    }

    private void ProcessLine(string logFile, string line, LogState state)
    {
        if (line.Length < 19) return;
        var timestamp = line[..19];
        state.LineNumber++;
        if (state.RoomClearCountdown > 0 && --state.RoomClearCountdown == 0)
        {
            state.RoomName = "";
            state.Location = "";
        }
        for (var i = state.PendingAvatarSwitches.Count - 1; i >= 0; i--)
        {
            var pending = state.PendingAvatarSwitches[i] with { Remaining = state.PendingAvatarSwitches[i].Remaining - 1 };
            if (pending.Remaining <= 0) state.PendingAvatarSwitches.RemoveAt(i);
            else state.PendingAvatarSwitches[i] = pending;
        }
        state.PendingAvatarDownloads.RemoveAll(item => state.LineNumber - item.LineNumber > 24);
        state.AvatarIdCandidates.RemoveAll(item => state.LineNumber - item.LineNumber > 140);

        var enteringIndex = line.IndexOf("[Behaviour] Entering Room:", StringComparison.OrdinalIgnoreCase);
        if (enteringIndex >= 0)
        {
            state.RoomName = line[(enteringIndex + "[Behaviour] Entering Room:".Length)..].Trim();
        }

        var joiningIndex = line.IndexOf("[Behaviour] Joining ", StringComparison.OrdinalIgnoreCase);
        if (joiningIndex >= 0 && !line.Contains("] Joining or Creating Room: ", StringComparison.OrdinalIgnoreCase) && !line.Contains("] Joining friend: ", StringComparison.OrdinalIgnoreCase))
        {
            state.Location = line[(joiningIndex + "[Behaviour] Joining ".Length)..].Trim();
            state.RoomClearCountdown = 0;
            Emit("world-changed", timestamp, "", "", "", "", state.RoomName, state.Location, logFile);
        }

        if (line.Contains("[Behaviour] OnLeftRoom", StringComparison.OrdinalIgnoreCase) || line.Contains("[Behaviour] Successfully left room", StringComparison.OrdinalIgnoreCase))
        {
            Emit("world-left", timestamp, "", "", "", "", state.RoomName, state.Location, logFile);
            state.RoomClearCountdown = 200;
        }

        var joined = JoinedPlayerRegex.Match(line);
        if (joined.Success && !joined.Groups["name"].Value.TrimStart().StartsWith(":", StringComparison.Ordinal))
        {
            var name = joined.Groups["name"].Value.Trim();
            var userId = joined.Groups["id"].Value.Trim();
            if (!string.IsNullOrWhiteSpace(userId)) state.UserIds[name] = userId;
            Emit("player-joined", timestamp, name, userId, "", "", state.RoomName, state.Location, logFile);
        }

        var left = LeftPlayerRegex.Match(line);
        if (left.Success && !left.Groups["name"].Value.TrimStart().StartsWith(":", StringComparison.Ordinal))
        {
            var name = left.Groups["name"].Value.Trim();
            var userId = left.Groups["id"].Value.Trim();
            if (string.IsNullOrWhiteSpace(userId)) state.UserIds.TryGetValue(name, out userId);
            Emit("player-left", timestamp, name, userId ?? "", "", "", state.RoomName, state.Location, logFile);
        }

        var switching = AvatarSwitchRegex.Match(line);
        if (switching.Success)
        {
            state.PendingAvatarSwitches.Add(new PendingAvatarSwitch(
                switching.Groups["name"].Value.Trim(),
                switching.Groups["avatar"].Value.Trim(),
                timestamp,
                state.RoomName,
                state.Location,
                state.LineNumber,
                40));
        }

        var analysis = AvatarAnalysisRegex.Match(line);
        if (analysis.Success) state.AvatarIdCandidates.Add(new LiveAvatarIdCandidate(analysis.Groups["id"].Value, state.LineNumber));

        var download = AvatarDownloadRegex.Match(line);
        if (download.Success) state.PendingAvatarDownloads.Add(new PendingAvatarDownload(download.Groups["worn"].Value == "0", state.LineNumber));

        var unpack = AvatarUnpackRegex.Match(line);
        if (unpack.Success && state.PendingAvatarDownloads.Count > 0)
        {
            var isRemote = state.PendingAvatarDownloads[^1].IsRemote;
            state.PendingAvatarDownloads.RemoveAt(state.PendingAvatarDownloads.Count - 1);
            var avatarName = unpack.Groups["name"].Value.Trim();
            var pendingIndex = state.PendingAvatarSwitches.FindLastIndex(item => string.Equals(item.AvatarName, avatarName, StringComparison.OrdinalIgnoreCase) && state.LineNumber - item.LineNumber <= 120);
            if (pendingIndex < 0) pendingIndex = state.PendingAvatarSwitches.FindLastIndex(item => state.LineNumber - item.LineNumber <= 120);
            if (pendingIndex >= 0)
            {
                var pending = state.PendingAvatarSwitches[pendingIndex];
                state.PendingAvatarSwitches.RemoveAt(pendingIndex);
                if (isRemote)
                {
                    var candidate = state.AvatarIdCandidates.LastOrDefault(item => item.LineNumber >= pending.LineNumber && item.LineNumber <= state.LineNumber && state.LineNumber - item.LineNumber <= 120);
                    if (candidate is not null) state.AvatarIdCandidates.Remove(candidate);
                    Emit("avatar-changed", pending.Timestamp, pending.DisplayName, state.UserIds.GetValueOrDefault(pending.DisplayName, ""), pending.AvatarName, candidate?.AvatarId ?? "", pending.RoomName, pending.Location, logFile);
                }
                else
                {
                    state.PendingLocalAvatar = pending;
                }
            }
        }

        if (line.Contains("Loading Avatar Data:", StringComparison.OrdinalIgnoreCase))
        {
            var avatar = AvatarIdRegex.Match(line);
            var pending = state.PendingLocalAvatar;
            if (avatar.Success && pending is not null && state.LineNumber - pending.LineNumber <= 24)
            {
                state.PendingLocalAvatar = null;
                Emit("avatar-changed", pending.Timestamp, pending.DisplayName, state.UserIds.GetValueOrDefault(pending.DisplayName, ""), pending.AvatarName, avatar.Value, pending.RoomName, pending.Location, logFile);
            }
        }
    }

    private void Emit(string type, string timestamp, string displayName, string userId, string avatarName, string avatarId, string worldName, string location, string logFile)
    {
        if (!_emitEvents) return;
        var worldId = WorldIdFromLocation(location);
        var eventId = string.Join("|", logFile, timestamp, type, userId, displayName, avatarId, avatarName, location);
        _onEvent(new VrChatLiveLogEvent(eventId, type, timestamp, displayName, userId, avatarName, avatarId, worldName, location, worldId, logFile));
    }

    private static string WorldIdFromLocation(string location)
    {
        var value = location?.Trim() ?? "";
        if (!value.StartsWith("wrld_", StringComparison.OrdinalIgnoreCase)) return "";
        var colon = value.IndexOf(':');
        return colon > 0 ? value[..colon] : value;
    }
}

internal sealed class VrChatPipelineClient
{
    private static readonly Uri PipelineUriBase = new("wss://pipeline.vrchat.cloud/");
    private readonly VrChatClient _vrchat;
    private readonly Func<VrChatPipelineEvent, Task> _onEvent;
    private readonly Func<VrChatPipelineStatus, Task> _onStatus;
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _worker;
    private bool _connected;
    private string _state = "Stopped";
    private int _eventsReceived;
    private string _lastEventType = "";
    private string _lastReceivedAt = "";
    private int _reconnectAttempts;
    private string _lastError = "";

    public VrChatPipelineClient(VrChatClient vrchat, Func<VrChatPipelineEvent, Task> onEvent, Func<VrChatPipelineStatus, Task> onStatus)
    {
        _vrchat = vrchat;
        _onEvent = onEvent;
        _onStatus = onStatus;
    }

    public async Task<VrChatPipelineStatus> StartAsync()
    {
        lock (_gate)
        {
            if (_worker is { IsCompleted: false }) return Status();
            _cts = new CancellationTokenSource();
            _state = "Connecting";
            _worker = Task.Run(() => RunAsync(_cts.Token));
        }
        await Task.Delay(50);
        return Status();
    }

    public void Stop()
    {
        VrChatPipelineStatus status;
        lock (_gate)
        {
            _cts?.Cancel();
            _cts = null;
            _connected = false;
            _state = "Stopped";
            status = CurrentStatusLocked();
        }
        _ = _onStatus(status);
    }

    public VrChatPipelineStatus Status()
    {
        lock (_gate) return CurrentStatusLocked();
    }

    private async Task RunAsync(CancellationToken token)
    {
        var delay = TimeSpan.FromSeconds(2);
        while (!token.IsCancellationRequested)
        {
            try
            {
                await SetStateAsync(false, "Connecting");
                var auth = await _vrchat.GetPipelineTokenAsync();
                var uri = new Uri($"{PipelineUriBase}?auth={auth.Trim()}");
                using var socket = new ClientWebSocket();
                ConfigurePipelineSocket(socket);
                await socket.ConnectAsync(uri, token);
                lock (_gate)
                {
                    _reconnectAttempts = 0;
                    _lastError = "";
                }
                await SetStateAsync(true, "Connected");
                delay = TimeSpan.FromSeconds(2);
                await ReceiveLoopAsync(socket, token);
                if (!token.IsCancellationRequested)
                {
                    lock (_gate)
                    {
                        _connected = false;
                        _reconnectAttempts++;
                        _lastError = "Pipeline closed";
                    }
                    await SetStateAsync(false, "Reconnecting: pipeline closed");
                    try { await Task.Delay(delay, token); } catch { break; }
                    delay = TimeSpan.FromSeconds(Math.Min(60, delay.TotalSeconds * 1.7));
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    _connected = false;
                    _reconnectAttempts++;
                    _lastError = ex.Message;
                }
                await SetStateAsync(false, $"Reconnecting: {ex.Message}");
                try { await Task.Delay(delay, token); } catch { break; }
                delay = TimeSpan.FromSeconds(Math.Min(60, delay.TotalSeconds * 1.7));
            }
        }
        await SetStateAsync(false, "Stopped");
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken token)
    {
        var buffer = new byte[64 * 1024];
        while (socket.State == WebSocketState.Open && !token.IsCancellationRequested)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", token); } catch { }
                    return;
                }
                ms.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            var text = Encoding.UTF8.GetString(ms.ToArray());
            var evt = ParseEvent(text);
            if (evt is null) continue;
            lock (_gate)
            {
                _eventsReceived++;
                _lastEventType = evt.Type;
                _lastReceivedAt = evt.ReceivedAt;
            }
            await _onEvent(evt);
        }
    }

    private static void ConfigurePipelineSocket(ClientWebSocket socket)
    {
        TrySetHeader(socket, "Origin", "https://vrchat.com");
        TrySetHeader(socket, "User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) VRCNeph/1.0");
        TrySetHeader(socket, "Pragma", "no-cache");
        TrySetHeader(socket, "Cache-Control", "no-cache");
        TrySetHeader(socket, "Accept-Language", "en-US,en;q=0.9");
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
    }

    private static void TrySetHeader(ClientWebSocket socket, string name, string value)
    {
        try { socket.Options.SetRequestHeader(name, value); }
        catch { }
    }

    private static VrChatPipelineEvent? ParseEvent(string text)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var type = ReadString(doc.RootElement, "type") ?? "";
            if (string.IsNullOrWhiteSpace(type)) return null;
            JsonElement content;
            if (doc.RootElement.TryGetProperty("content", out var rawContent))
            {
                if (rawContent.ValueKind == JsonValueKind.String)
                {
                    var contentText = rawContent.GetString() ?? "{}";
                    using var contentDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(contentText) ? "{}" : contentText);
                    content = contentDoc.RootElement.Clone();
                }
                else
                {
                    content = rawContent.Clone();
                }
            }
            else
            {
                content = doc.RootElement.Clone();
            }
            return new VrChatPipelineEvent(type, content, DateTimeOffset.UtcNow.ToString("O"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task SetStateAsync(bool connected, string state)
    {
        VrChatPipelineStatus status;
        lock (_gate)
        {
            _connected = connected;
            _state = state;
            status = CurrentStatusLocked();
        }
        await _onStatus(status);
    }

    private VrChatPipelineStatus CurrentStatusLocked() => new(_connected, _state, _eventsReceived, _lastEventType, _lastReceivedAt, _reconnectAttempts, _lastError);

    private static string? ReadString(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

internal sealed class VrChatClient
{
    private const int DefaultAvatarFavoriteGroupLimit = 1;
    private const int DefaultWorldFavoriteGroupLimit = 4;
    private const int DefaultFriendFavoriteGroupLimit = 4;
    private const int DefaultFavoritesPerGroupLimit = 50;
    private static readonly Uri ApiBase = new("https://api.vrchat.cloud/api/1/");
    private readonly CookieContainer _cookies = new();
    private readonly HttpClient _client;
    private readonly string _sessionPath = AppPaths.SessionPath;
    private readonly VrChatRateLimitGate _favoriteRateLimitGate = new();
    public VrChatClient()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_sessionPath)!);
        LoadCookies();
        _client = new HttpClient(new HttpClientHandler { CookieContainer = _cookies, UseCookies = true, AutomaticDecompression = DecompressionMethods.All }) { BaseAddress = ApiBase, Timeout = TimeSpan.FromSeconds(45) };
        _client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("VRCNeph", "1.0"));
    }
    public bool HasSavedSession => File.Exists(_sessionPath);
    public async Task<string> GetPipelineTokenAsync()
    {
        using var response = await _client.GetAsync("auth");
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"VRChat pipeline token returned {(int)response.StatusCode}.");
        using var doc = JsonDocument.Parse(json);
        var token = ReadString(doc.RootElement, "token") ?? ReadString(doc.RootElement, "authToken") ?? "";
        if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("VRChat did not return a pipeline token.");
        return token;
    }
    public async Task<VrChatSessionState> GetSessionAsync()
    {
        try { var user = await GetCurrentUserAsync(includeProfile: true); return new(true, false, [], user); }
        catch { return new(false, false, [], null); }
    }
    public async Task<int> GetAvatarFavoriteGroupLimitAsync()
    {
        var result = await GetFavoriteLimitsAsync();
        return result.AvatarGroupLimit;
    }
    public async Task<VrChatFavoriteLimits> GetFavoriteLimitsAsync()
    {
        try
        {
            using var response = await _client.GetAsync("auth/user/favoritelimits");
            if (!response.IsSuccessStatusCode) return VrChatFavoriteLimits.Default;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return ReadFavoriteLimits(doc.RootElement);
        }
        catch
        {
            return VrChatFavoriteLimits.Default;
        }
    }
    public async Task<VrChatSessionState> LoginAsync(LoginInput input)
    {
        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{input.Username}:{input.Password}"));
        using var request = new HttpRequestMessage(HttpMethod.Get, "auth/user");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", token);
        using var response = await _client.SendAsync(request);
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"VRChat login returned {(int)response.StatusCode}.");
        SaveCookies();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("requiresTwoFactorAuth", out var methods) && methods.ValueKind == JsonValueKind.Array) return new(false, true, methods.EnumerateArray().Select(x => x.GetString() ?? "totp").ToArray(), null);
        return new(true, false, [], await EnrichUserProfileAsync(ReadUser(doc.RootElement)));
    }
    public async Task<VrChatSessionState> TwoFactorAsync(TwoFactorInput input)
    {
        var path = input.Method == "emailOtp" ? "auth/twofactorauth/emailotp/verify" : "auth/twofactorauth/totp/verify";
        using var response = await _client.PostAsync(path, new StringContent(JsonSerializer.Serialize(new { code = input.Code }), Encoding.UTF8, "application/json"));
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"VRChat two-factor returned {(int)response.StatusCode}.");
        SaveCookies();
        return await GetSessionAsync();
    }
    public VrChatSessionState Logout()
    {
        foreach (Cookie cookie in _cookies.GetCookies(ApiBase)) cookie.Expired = true;
        if (File.Exists(_sessionPath)) File.Delete(_sessionPath);
        return new(false, false, [], null);
    }
    public async Task<VrChatSessionState> UpdateCurrentUserAsync(VrChatProfileUpdateInput input)
    {
        var current = await GetCurrentUserAsync();
        if (string.IsNullOrWhiteSpace(current.Id)) throw new InvalidOperationException("Not signed in.");
        var status = CleanProfileStatus(input.Status, current.Status);
        var statusDescription = (input.StatusDescription ?? "").Trim();
        var bio = (input.Bio ?? "").Trim();
        var pronouns = (input.Pronouns ?? "").Trim();
        if (pronouns.Length > 32) pronouns = pronouns[..32];
        var bioLinks = (input.BioLinks ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .ToArray();
        var userPayload = new Dictionary<string, object?>
        {
            ["status"] = status,
            ["statusDescription"] = statusDescription,
            ["pronouns"] = pronouns
        };
        using (var response = await _client.PutAsync($"users/{WebUtility.UrlEncode(current.Id)}", new StringContent(JsonSerializer.Serialize(userPayload, ProgramJson.Options), Encoding.UTF8, "application/json")))
        {
            await ReadActionResponseAsync(response, "Update profile failed.");
        }

        var profilePayload = new Dictionary<string, object?>
        {
            ["bio"] = bio,
            ["bioLinks"] = bioLinks
        };
        using (var response = await _client.PutAsync($"profile/{WebUtility.UrlEncode(current.Id)}", new StringContent(JsonSerializer.Serialize(profilePayload, ProgramJson.Options), Encoding.UTF8, "application/json")))
        {
            await ReadActionResponseAsync(response, "Update profile failed.");
        }
        return await GetSessionAsync();
    }
    public async Task<AvatarInput> FetchAvatarAsync(string id)
    {
        id = id.Trim();
        using var response = await _client.GetAsync($"avatars/{WebUtility.UrlEncode(id)}");
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.NotFound || json.Contains("not found", StringComparison.OrdinalIgnoreCase))
            {
                return new AvatarInput
                {
                    AvatarId = id,
                    Name = "",
                    ReleaseStatus = "deleted",
                    SourceUrl = $"https://vrchat.com/home/avatar/{id}",
                    Source = "vrchat-deleted",
                    RawJson = json
                };
            }

            if (response.StatusCode == HttpStatusCode.Forbidden || json.Contains("private", StringComparison.OrdinalIgnoreCase))
            {
                return new AvatarInput
                {
                    AvatarId = id,
                    Name = "",
                    ReleaseStatus = "private",
                    SourceUrl = $"https://vrchat.com/home/avatar/{id}",
                    Source = "vrchat-private",
                    RawJson = json
                };
            }

            throw new InvalidOperationException($"VRChat returned {(int)response.StatusCode}.");
        }
        using var doc = JsonDocument.Parse(json);
        return await EnrichAvatarAuthorAsync(ReadAvatar(doc.RootElement));
    }
    public async Task<VrChatAvatarStylesResult> GetAvatarStylesAsync()
    {
        using var response = await _client.GetAsync("avatarStyles");
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"VRChat avatar styles returned {(int)response.StatusCode}.");
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
        var styles = new List<VrChatAvatarStyle>();
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var id = ReadString(item, "id") ?? ReadString(item, "styleId") ?? "";
                var name = ReadString(item, "styleName") ?? ReadString(item, "name") ?? id;
                if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name)) styles.Add(new(id, name));
            }
        }
        return new(styles);
    }
    public async Task<AvatarInput> UpdateAvatarAsync(VrChatAvatarUpdateInput input)
    {
        var avatar = await RequireOwnedAvatarAsync(input.Id);
        var payload = new Dictionary<string, object?> { ["id"] = avatar.AvatarId };
        if (input.Name is not null)
        {
            var name = input.Name.Trim();
            if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("Avatar name is required.");
            payload["name"] = name;
        }
        if (input.Description is not null) payload["description"] = input.Description.Trim();
        if (input.ReleaseStatus is not null)
        {
            var releaseStatus = input.ReleaseStatus.Trim().ToLowerInvariant();
            if (releaseStatus is not ("public" or "private")) throw new InvalidOperationException("Avatar visibility must be public or private.");
            payload["releaseStatus"] = releaseStatus;
        }
        if (input.Tags is not null)
        {
            payload["tags"] = input.Tags
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(64)
                .ToArray();
        }
        if (input.PrimaryStyle is not null) payload["primaryStyle"] = input.PrimaryStyle.Trim();
        if (input.SecondaryStyle is not null) payload["secondaryStyle"] = input.SecondaryStyle.Trim();
        if (payload.Count == 1) return avatar;
        using var response = await _client.PutAsync($"avatars/{WebUtility.UrlEncode(avatar.AvatarId)}", new StringContent(JsonSerializer.Serialize(payload, ProgramJson.Options), Encoding.UTF8, "application/json"));
        await ReadActionResponseAsync(response, "Update avatar failed.");
        return await FetchAvatarAsync(avatar.AvatarId);
    }
    public async Task<object> DeleteAvatarAsync(string id)
    {
        var avatar = await RequireOwnedAvatarAsync(id);
        using var response = await _client.DeleteAsync($"avatars/{WebUtility.UrlEncode(avatar.AvatarId)}");
        await ReadActionResponseAsync(response, "Delete avatar failed.");
        return new { deleted = true, avatarId = avatar.AvatarId };
    }
    public async Task<AvatarInput> UpdateAvatarImageAsync(VrChatAvatarImageInput input)
    {
        var avatar = await RequireOwnedAvatarAsync(input.AvatarId);
        var encoded = (input.ImageData ?? "").Trim();
        var comma = encoded.IndexOf(',');
        if (comma >= 0) encoded = encoded[(comma + 1)..];
        if (string.IsNullOrWhiteSpace(encoded)) throw new InvalidOperationException("Choose an image first.");
        byte[] sourceBytes;
        try { sourceBytes = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw new InvalidOperationException("The selected image could not be read."); }
        if (sourceBytes.Length == 0 || sourceBytes.Length > 20_000_000) throw new InvalidOperationException("Choose an image smaller than 20 MB.");
        byte[] pngBytes;
        try
        {
            using var sourceStream = new MemoryStream(sourceBytes);
            using var source = Image.FromStream(sourceStream);
            var scale = Math.Min(1d, Math.Min(2000d / Math.Max(1, source.Width), 2000d / Math.Max(1, source.Height)));
            var width = Math.Max(1, (int)Math.Round(source.Width * scale));
            var height = Math.Max(1, (int)Math.Round(source.Height * scale));
            using var bitmap = new Bitmap(width, height);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.Transparent);
                graphics.DrawImage(source, new Rectangle(0, 0, width, height));
            }
            using var output = new MemoryStream();
            bitmap.Save(output, ImageFormat.Png);
            pngBytes = output.ToArray();
        }
        catch (Exception ex) when (ex is ArgumentException or ExternalException or OutOfMemoryException)
        {
            throw new InvalidOperationException("Choose a valid PNG, JPG, GIF, or BMP image.");
        }
        if (pngBytes.Length > 10_000_000) throw new InvalidOperationException("Choose an image smaller than 10 MB.");
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("avatarimage"), "tag");
        var imageContent = new ByteArrayContent(pngBytes);
        imageContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(imageContent, "file", "blob");
        using var uploadResponse = await _client.PostAsync("file/image", form);
        var uploadJson = await uploadResponse.Content.ReadAsStringAsync();
        if (!uploadResponse.IsSuccessStatusCode)
        {
            var message = TryReadErrorMessage(uploadJson);
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(message) ? $"Upload avatar image returned {(int)uploadResponse.StatusCode}." : message);
        }
        var imageUrl = FindJsonString(uploadJson, "fileUrl", "imageUrl", "url");
        if (string.IsNullOrWhiteSpace(imageUrl)) throw new InvalidOperationException("VRChat did not return the uploaded image URL.");
        var payload = JsonSerializer.Serialize(new { id = avatar.AvatarId, imageUrl }, ProgramJson.Options);
        using var response = await _client.PutAsync($"avatars/{WebUtility.UrlEncode(avatar.AvatarId)}", new StringContent(payload, Encoding.UTF8, "application/json"));
        await ReadActionResponseAsync(response, "Set avatar image failed.");
        return await FetchAvatarAsync(avatar.AvatarId);
    }
    private async Task<AvatarInput> RequireOwnedAvatarAsync(string id)
    {
        var avatarId = (id ?? "").Trim();
        if (string.IsNullOrWhiteSpace(avatarId) || !avatarId.StartsWith("avtr_", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("A valid VRChat avatar ID is required.");
        var current = await GetCurrentUserAsync();
        if (string.IsNullOrWhiteSpace(current.Id)) throw new InvalidOperationException("Not signed in to VRChat.");
        var avatar = await FetchAvatarAsync(avatarId);
        if (!avatar.AuthorId.Equals(current.Id, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("You can only edit your own uploaded avatars.");
        return avatar;
    }
    private static string FindJsonString(string json, params string[] names)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return FindJsonString(doc.RootElement, names) ?? "";
        }
        catch { return ""; }
    }
    private static string? FindJsonString(JsonElement element, IReadOnlyCollection<string> names)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in names) if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())) return value.GetString();
            foreach (var property in element.EnumerateObject())
            {
                var nested = FindJsonString(property.Value, names);
                if (!string.IsNullOrWhiteSpace(nested)) return nested;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var nested = FindJsonString(item, names);
                if (!string.IsNullOrWhiteSpace(nested)) return nested;
            }
        }
        return null;
    }
    public async Task<AvatarInput> CurrentAvatarAsync()
    {
        var user = await GetCurrentUserAsync();
        if (string.IsNullOrWhiteSpace(user.CurrentAvatarId)) throw new InvalidOperationException("No current avatar is available.");
        return await FetchAvatarAsync(user.CurrentAvatarId);
    }
    public async Task<AvatarInput> GetUserCurrentAvatarAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("User not found.");
        using var response = await _client.GetAsync($"users/{WebUtility.UrlEncode(id.Trim())}/avatar");
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.Forbidden || response.StatusCode == HttpStatusCode.NotFound)
            {
                return new AvatarInput
                {
                    Name = "",
                    Description = response.StatusCode == HttpStatusCode.NotFound
                        ? "VRChat no longer exposes this user's current avatar."
                        : "VRChat did not allow current avatar details to be fetched.",
                    ReleaseStatus = response.StatusCode == HttpStatusCode.NotFound ? "deleted" : "private",
                    Source = "vrchat-unavailable",
                    RawJson = json
                };
            }
            throw new InvalidOperationException($"VRChat user avatar returned {(int)response.StatusCode}.");
        }
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("VRChat returned an unexpected user avatar response.");
        return await EnrichAvatarAuthorAsync(ReadAvatar(doc.RootElement));
    }
    private async Task<AvatarInput> EnrichAvatarAuthorAsync(AvatarInput avatar)
    {
        var authorId = avatar.AuthorId?.Trim() ?? "";
        var authorName = avatar.AuthorName?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(authorId) && authorName.StartsWith("usr_", StringComparison.OrdinalIgnoreCase))
        {
            authorId = authorName;
            avatar.AuthorId = authorId;
            avatar.AuthorName = "";
        }
        if (!authorName.Equals(authorId, StringComparison.OrdinalIgnoreCase) && !authorName.StartsWith("usr_", StringComparison.OrdinalIgnoreCase)) return avatar;
        if (string.IsNullOrWhiteSpace(authorId)) return avatar;
        try
        {
            using var response = await _client.GetAsync($"users/{WebUtility.UrlEncode(authorId)}");
            if (!response.IsSuccessStatusCode) return avatar;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var displayName = ReadString(doc.RootElement, "displayName") ?? "";
            if (!string.IsNullOrWhiteSpace(displayName)) avatar.AuthorName = displayName;
        }
        catch { }
        return avatar;
    }
    public async Task<VrChatCurrentLocationResult> GetCurrentLocationAsync()
    {
        if (!VrChatLogWatcher.IsVrChatRunning()) return new VrChatCurrentLocationResult("", "", "", null);
        var user = await GetCurrentUserAsync();
        var location = user.Location ?? "";
        var worldId = user.WorldId;
        var instanceId = user.InstanceId ?? "";
        if (string.IsNullOrWhiteSpace(worldId) && location.StartsWith("wrld_", StringComparison.OrdinalIgnoreCase))
        {
            var colon = location.IndexOf(':');
            worldId = colon > 0 ? location[..colon] : location;
            if (string.IsNullOrWhiteSpace(instanceId) && colon > 0) instanceId = location[(colon + 1)..];
        }
        var apiLocationIsHidden = string.IsNullOrWhiteSpace(location)
            || location.Equals("offline", StringComparison.OrdinalIgnoreCase)
            || location.Equals("private", StringComparison.OrdinalIgnoreCase);
        var apiLocationMissingInstance = string.IsNullOrWhiteSpace(instanceId)
            && !string.IsNullOrWhiteSpace(location)
            && !location.Equals("offline", StringComparison.OrdinalIgnoreCase)
            && !location.Equals("private", StringComparison.OrdinalIgnoreCase)
            && !location.Contains(':');
        if (apiLocationIsHidden || apiLocationMissingInstance)
        {
            var latest = VrChatLogWatcher.LatestWorldLocation();
            if (latest.Found && !string.IsNullOrWhiteSpace(latest.WorldId))
            {
                location = latest.Location;
                worldId = latest.WorldId;
                var colon = location.IndexOf(':');
                if (string.IsNullOrWhiteSpace(instanceId) && colon > 0) instanceId = location[(colon + 1)..];
            }
        }

        VrChatWorldSummary? world = null;
        if (!string.IsNullOrWhiteSpace(worldId))
        {
            try { world = await GetWorldAsync(worldId); } catch { }
        }

        return new VrChatCurrentLocationResult(location, worldId ?? "", instanceId, world);
    }
    public async Task<VrChatFriendListResult> GetFriendsAsync(PageInput input)
    {
        var limit = Math.Clamp(input.Limit <= 0 ? 100 : input.Limit, 1, 100);
        var offset = Math.Max(0, input.Offset);
        var friends = new List<VrChatFriendSummary>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var offline in new[] { false, true })
        {
            var localOffset = offset;
            while (true)
            {
                using var response = await _client.GetAsync($"auth/user/friends?n={limit}&offset={localOffset}&offline={offline.ToString().ToLowerInvariant()}");
                var json = await response.Content.ReadAsStringAsync();
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"VRChat friends returned {(int)response.StatusCode}.");
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) break;
                var count = doc.RootElement.GetArrayLength();
                if (count == 0) break;
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    var friend = ReadFriend(item, !offline);
                    if (!string.IsNullOrWhiteSpace(friend.Id) && seen.Add(friend.Id)) friends.Add(friend);
                }
                if (count < limit) break;
                localOffset += count;
            }
        }
        friends = friends
            .OrderByDescending(x => !string.IsNullOrWhiteSpace(x.Location) && !x.Location.Equals("offline", StringComparison.OrdinalIgnoreCase))
            .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new VrChatFriendListResult(friends, false);
    }
    public async Task<VrChatFriendSummary> GetFriendAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("Friend not found.");
        using var response = await _client.GetAsync($"users/{WebUtility.UrlEncode(id)}");
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"VRChat user details returned {(int)response.StatusCode}.");
        using var doc = JsonDocument.Parse(json);
        var friend = ReadFriend(doc.RootElement);
        var profile = await GetPublicProfileAsync(id);
        if (profile is null) return friend with { RawJson = JsonSerializer.Serialize(doc.RootElement, ProgramJson.Options) };
        var enriched = MergePublicProfileIntoFriend(friend, profile.Value);
        return enriched with
        {
            RawJson = JsonSerializer.Serialize(new { user = doc.RootElement, profile = profile.Value }, ProgramJson.Options)
        };
    }
    public async Task<VrChatFriendListResult> GetFavoriteFriendsAsync(PageInput input)
    {
        var limit = Math.Clamp(input.Limit <= 0 ? 100 : input.Limit, 1, 100);
        var offset = Math.Max(0, input.Offset);
        var friends = new List<VrChatFriendSummary>();
        using var response = await _client.GetAsync($"favorites?type=friend&n={limit}&offset={offset}");
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"VRChat favorite friends returned {(int)response.StatusCode}.");
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var id = ReadString(item, "favoriteId") ?? "";
                if (!id.StartsWith("usr_", StringComparison.OrdinalIgnoreCase)) continue;
                var tags = ReadStringArray(item, "tags");
                try
                {
                    var friend = await GetFriendAsync(id);
                    friends.Add(friend with { FavoriteTags = tags, IsFriend = true });
                }
                catch
                {
                    friends.Add(new VrChatFriendSummary(id, id, "", "", "", "", "", IsFriend: true, FavoriteTags: tags, RawJson: JsonSerializer.Serialize(item, ProgramJson.Options)));
                }
            }
        }
        return new VrChatFriendListResult(friends, friends.Count == limit);
    }
    public async Task<VrChatUserGroupsResult> GetUserGroupsAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("User not found.");
        using var response = await _client.GetAsync($"users/{WebUtility.UrlEncode(id)}/groups");
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) return new VrChatUserGroupsResult([]);
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
        var groups = new List<VrChatUserGroupSummary>();
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var nested = item.TryGetProperty("group", out var groupElement) && groupElement.ValueKind == JsonValueKind.Object ? groupElement : default;
                var hasNested = nested.ValueKind == JsonValueKind.Object;
                groups.Add(new VrChatUserGroupSummary(
                    ReadString(item, "groupId") ?? (hasNested ? ReadString(nested, "id") ?? ReadString(nested, "groupId") : null) ?? ReadString(item, "id") ?? "",
                    (hasNested ? ReadString(nested, "name") ?? ReadString(nested, "groupName") : null) ?? ReadString(item, "name") ?? ReadString(item, "groupName") ?? "",
                    (hasNested ? ReadFullGroupShortCode(nested) : "") is { Length: > 0 } nestedShortCode ? nestedShortCode : ReadFullGroupShortCode(item),
                    (hasNested ? ReadString(nested, "memberCount") ?? ReadValueString(nested, "memberCount") : null) ?? ReadString(item, "memberCount") ?? ReadValueString(item, "memberCount"),
                    (hasNested ? ReadString(nested, "description") : null) ?? ReadString(item, "description") ?? "",
                    (hasNested ? ReadString(nested, "iconUrl") ?? ReadString(nested, "bannerUrl") : null) ?? ReadString(item, "iconUrl") ?? ReadString(item, "bannerUrl") ?? ""));
            }
        }
        return new VrChatUserGroupsResult(groups.Where(x => !string.IsNullOrWhiteSpace(x.Id) || !string.IsNullOrWhiteSpace(x.Name)).ToList());
    }
    public async Task<VrChatGroupDetail> GetGroupDetailAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("Group not found.");
        id = id.Trim();
        using var response = await _client.GetAsync($"groups/{WebUtility.UrlEncode(id)}");
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            var searched = await TryFindGroupDetailByQueryAsync(id);
            if (searched is not null) return searched;
            throw new InvalidOperationException($"VRChat group returned {(int)response.StatusCode}.");
        }
        return ReadGroupDetailJson(json, id);
    }
    private async Task<VrChatGroupDetail?> TryFindGroupDetailByQueryAsync(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        using var response = await _client.GetAsync($"groups?query={WebUtility.UrlEncode(query)}&n=20&offset=0");
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
        var normalized = query.Trim().TrimStart('#');
        JsonElement? selected = null;
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var id = ReadString(item, "id") ?? ReadString(item, "groupId") ?? "";
            var shortCode = ReadFullGroupShortCode(item);
            var name = ReadString(item, "name") ?? "";
            if (id.Equals(normalized, StringComparison.OrdinalIgnoreCase) ||
                shortCode.Equals(normalized, StringComparison.OrdinalIgnoreCase) ||
                name.Equals(normalized, StringComparison.OrdinalIgnoreCase))
            {
                selected = item;
                break;
            }
            selected ??= item;
        }
        if (selected is not JsonElement match) return null;
        var matchedId = ReadString(match, "id") ?? ReadString(match, "groupId") ?? "";
        if (matchedId.StartsWith("grp_", StringComparison.OrdinalIgnoreCase))
        {
            using var detailResponse = await _client.GetAsync($"groups/{WebUtility.UrlEncode(matchedId)}");
            var detailJson = await detailResponse.Content.ReadAsStringAsync();
            if (detailResponse.IsSuccessStatusCode) return ReadGroupDetailJson(detailJson, matchedId);
        }
        return ReadGroupDetailElement(match, matchedId);
    }
    private static VrChatGroupDetail ReadGroupDetailJson(string json, string fallbackId)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        return ReadGroupDetailElement(doc.RootElement, fallbackId, json);
    }
    private static VrChatGroupDetail ReadGroupDetailElement(JsonElement root, string fallbackId, string? rawJson = null)
    {
        return new VrChatGroupDetail(
            ReadString(root, "id") ?? ReadString(root, "groupId") ?? fallbackId,
            ReadString(root, "name") ?? "",
            ReadFullGroupShortCode(root),
            ReadString(root, "memberCount") ?? ReadValueString(root, "memberCount"),
            ReadString(root, "description") ?? "",
            ReadString(root, "iconUrl") ?? "",
            ReadString(root, "bannerUrl") ?? "",
            ReadString(root, "ownerId") ?? "",
            ReadString(root, "ownerDisplayName") ?? ReadString(root, "ownerName") ?? ReadString(root, "authorName") ?? "",
            ReadString(root, "privacy") ?? "",
            ReadString(root, "joinState") ?? "",
            ReadString(root, "created_at") ?? ReadString(root, "createdAt") ?? "",
            rawJson ?? JsonSerializer.Serialize(root, ProgramJson.Options));
    }
    public async Task<VrChatGroupMembersResult> GetGroupMembersAsync(string id)
    {
        id = id.Trim();
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("Group not found.");
        var members = new List<VrChatGroupMemberSummary>();
        var limit = 100;
        var offset = 0;
        while (members.Count < 500)
        {
            using var response = await _client.GetAsync($"groups/{WebUtility.UrlEncode(id)}/members?n={limit}&offset={offset}");
            var json = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
            {
                if (members.Count > 0) break;
                throw new InvalidOperationException($"VRChat group members returned {(int)response.StatusCode}.");
            }
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) break;
            var count = doc.RootElement.GetArrayLength();
            if (count == 0) break;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var user = item.TryGetProperty("user", out var userElement) && userElement.ValueKind == JsonValueKind.Object ? userElement : default;
                var hasUser = user.ValueKind == JsonValueKind.Object;
                members.Add(new VrChatGroupMemberSummary(
                    ReadString(item, "userId") ?? (hasUser ? ReadString(user, "id") : null) ?? ReadString(item, "id") ?? "",
                    ReadString(item, "displayName") ?? ReadString(item, "name") ?? (hasUser ? ReadString(user, "displayName") : null) ?? "",
                    ReadString(item, "roleName") ?? ReadStringArray(item, "roleNames") ?? ReadStringArray(item, "roleIds"),
                    ReadString(item, "membershipStatus") ?? ReadString(item, "status") ?? "",
                    ReadString(item, "joinedAt") ?? ReadString(item, "created_at") ?? ReadString(item, "createdAt") ?? "",
                    ReadString(item, "iconUrl") ?? ReadString(item, "imageUrl") ?? (hasUser ? ReadProfileImage(user) : null) ?? "",
                    JsonSerializer.Serialize(item, ProgramJson.Options)));
            }
            if (count < limit) break;
            offset += count;
        }
        return new VrChatGroupMembersResult(members);
    }
    public async Task<AvatarListResult> GetUserUploadedAvatarsAsync(string id)
    {
        id = id.Trim();
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("User not found.");
        var owner = id.Equals("me", StringComparison.OrdinalIgnoreCase) ? "me" : id;
        var isCurrentUser = owner.Equals("me", StringComparison.OrdinalIgnoreCase);
        string[] paths = isCurrentUser
            ? ["avatars?user=me&releaseStatus=all"]
            :
            [
                $"avatars?userId={WebUtility.UrlEncode(owner)}",
                $"avatars?authorId={WebUtility.UrlEncode(owner)}",
                $"avatars?user={WebUtility.UrlEncode(owner)}"
            ];
        return new AvatarListResult(await ReadPagedAvatarsFromFirstWorkingPathAsync(paths, "VRChat user uploaded avatars"));
    }
    public async Task<VrChatWorldSearchResult> GetUserWorldsAsync(string id)
    {
        id = id.Trim();
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("User not found.");
        var owner = id.Equals("me", StringComparison.OrdinalIgnoreCase) ? "me" : id;
        string[] paths = owner.Equals("me", StringComparison.OrdinalIgnoreCase)
            ? ["worlds?user=me", "worlds?userId=me"]
            :
            [
                $"worlds?userId={WebUtility.UrlEncode(owner)}",
                $"worlds?authorId={WebUtility.UrlEncode(owner)}",
                $"worlds?user={WebUtility.UrlEncode(owner)}"
            ];
        return new VrChatWorldSearchResult(await ReadPagedWorldsFromFirstWorkingPathAsync(paths, "VRChat user worlds"), false);
    }
    public async Task<VrChatFriendListResult> GetMutualFriendsAsync(string id)
    {
        id = id.Trim();
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("User not found.");
        var paths = new[]
        {
            $"users/{WebUtility.UrlEncode(id)}/mutuals/friends",
            $"users/{WebUtility.UrlEncode(id)}/friends",
            $"users/{WebUtility.UrlEncode(id)}/friends?mutual=true",
            $"users/{WebUtility.UrlEncode(id)}/mutualFriends"
        };
        return new VrChatFriendListResult(await ReadPagedFriendsFromFirstWorkingPathAsync(paths, "VRChat mutual friends"), false);
    }
    public async Task<object> SendFriendRequestAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("User not found.");
        using var response = await _client.PostAsync($"user/{WebUtility.UrlEncode(id)}/friendRequest", null);
        return await ReadActionResponseAsync(response, "Friend request failed.");
    }
    public async Task<object> UnfriendAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("User not found.");
        using var response = await _client.DeleteAsync($"auth/user/friends/{WebUtility.UrlEncode(id)}");
        return await ReadActionResponseAsync(response, "Unfriend failed.");
    }
    public async Task<object> ModerateUserAsync(string id, string type)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("User not found.");
        var payload = JsonSerializer.Serialize(new { moderated = id, type });
        using var response = await _client.PostAsync("auth/user/playermoderations", new StringContent(payload, Encoding.UTF8, "application/json"));
        return await ReadActionResponseAsync(response, "Moderation failed.");
    }
    public async Task<object> UnmoderateUserAsync(string id, string type)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("User not found.");
        var payload = JsonSerializer.Serialize(new { moderated = id, type });
        using var response = await _client.PutAsync("auth/user/unplayermoderate", new StringContent(payload, Encoding.UTF8, "application/json"));
        return await ReadActionResponseAsync(response, "Unmoderation failed.");
    }
    public async Task<InviteMessageListResult> GetInviteMessagesAsync(string type)
    {
        var user = await GetCurrentUserAsync();
        var messageType = CleanInviteMessageType(type);
        using var response = await _client.GetAsync($"message/{WebUtility.UrlEncode(user.Id)}/{WebUtility.UrlEncode(messageType)}");
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"Invite messages returned {(int)response.StatusCode}.");
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var messages = new List<InviteMessageSummary>();
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                messages.Add(new InviteMessageSummary(
                    ReadInt(item, "slot"),
                    ReadString(item, "message") ?? "",
                    ReadString(item, "messageType") ?? messageType,
                    ReadBool(item, "canBeUpdated"),
                    ReadInt(item, "remainingCooldownMinutes")));
            }
        }
        return new InviteMessageListResult(messages.OrderBy(x => x.Slot).ToList());
    }
    public async Task<object> UpdateInviteMessageAsync(InviteMessageUpdateInput input)
    {
        var user = await GetCurrentUserAsync();
        var messageType = CleanInviteMessageType(input.Type);
        var slot = Math.Clamp(input.Slot, 0, 11);
        var message = (input.Message ?? "").Trim();
        if (message.Length > 64) message = message[..64];
        var payload = JsonSerializer.Serialize(new { message });
        using var response = await _client.PutAsync($"message/{WebUtility.UrlEncode(user.Id)}/{WebUtility.UrlEncode(messageType)}/{slot}", new StringContent(payload, Encoding.UTF8, "application/json"));
        await ReadActionResponseAsync(response, "Update invite message failed.");
        return new { type = messageType, slot, message };
    }
    public async Task<object> InviteUserAsync(InviteUserInput input)
    {
        if (string.IsNullOrWhiteSpace(input.UserId)) throw new InvalidOperationException("User not found.");
        var targetLocation = input.InstanceId?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(targetLocation))
        {
            var current = await GetCurrentLocationAsync();
            targetLocation = FullInstanceLocation(current.Location, current.WorldId, current.InstanceId);
        }
        else if (!targetLocation.StartsWith("wrld_", StringComparison.OrdinalIgnoreCase))
        {
            var current = await GetCurrentLocationAsync();
            var worldId = string.IsNullOrWhiteSpace(current.WorldId) ? ParseWorldId(current.Location) : current.WorldId;
            if (!string.IsNullOrWhiteSpace(worldId)) targetLocation = $"{worldId}:{targetLocation}";
        }
        if (IsInvalidInviteLocation(targetLocation))
        {
            throw new InvalidOperationException("You need to be in a joinable instance to invite someone.");
        }
        var worldName = "";
        var worldIdForName = ParseWorldId(targetLocation);
        try
        {
            var current = await GetCurrentLocationAsync();
            if (worldIdForName.Equals(current.WorldId, StringComparison.OrdinalIgnoreCase) && current.World is not null) worldName = current.World.Name;
        }
        catch { }
        var payload = JsonSerializer.Serialize(new { instanceId = targetLocation, worldId = targetLocation, worldName, messageSlot = input.MessageSlot });
        using var response = await _client.PostAsync($"invite/{WebUtility.UrlEncode(input.UserId)}", new StringContent(payload, Encoding.UTF8, "application/json"));
        return await ReadActionResponseAsync(response, "Invite failed.");
    }
    public async Task<object> RequestInviteAsync(RequestInviteInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Id)) throw new InvalidOperationException("User not found.");
        var payload = JsonSerializer.Serialize(new { requestSlot = input.MessageSlot });
        using var response = await _client.PostAsync($"requestInvite/{WebUtility.UrlEncode(input.Id)}", new StringContent(payload, Encoding.UTF8, "application/json"));
        return await ReadActionResponseAsync(response, "Request invite failed.");
    }
    public async Task<ChatMessageResult> SendChatMessageAsync(ChatMessageInput input)
    {
        var userId = input.UserId?.Trim() ?? "";
        var message = input.Message?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(userId)) throw new InvalidOperationException("User not found.");
        if (string.IsNullOrWhiteSpace(message)) throw new InvalidOperationException("Type a message first.");
        if (message.Length > 64) message = message[..64];

        var mode = (input.Mode ?? "auto").Trim().ToLowerInvariant();
        var canInvite = false;
        var instanceId = "";
        try
        {
            var current = await GetCurrentLocationAsync();
            instanceId = FullInstanceLocation(current.Location, current.WorldId, current.InstanceId);
            canInvite = !IsInvalidInviteLocation(instanceId);
        }
        catch { }
        var messageType = mode == "request" || (!canInvite && mode != "invite") ? "request" : "message";
        var slot = await UpdateFirstAvailableInviteMessageAsync(messageType, message);
        if (messageType == "message")
        {
            await InviteUserAsync(new InviteUserInput(userId, instanceId, slot));
            return new ChatMessageResult(userId, message, "invite", slot);
        }
        await RequestInviteAsync(new RequestInviteInput(userId, slot));
        return new ChatMessageResult(userId, message, "request", slot);
    }
    private async Task<int> UpdateFirstAvailableInviteMessageAsync(string messageType, string message)
    {
        var user = await GetCurrentUserAsync();
        var messages = await GetInviteMessagesAsync(messageType);
        var slot = messages.Messages
            .Where(x => x.CanBeUpdated && x.RemainingCooldownMinutes <= 0)
            .OrderByDescending(x => x.Slot)
            .FirstOrDefault();
        if (slot is null) throw new InvalidOperationException("No editable VRChat message slot is ready yet. VRChat puts edited message slots on cooldown.");
        var payload = JsonSerializer.Serialize(new { message });
        using var response = await _client.PutAsync($"message/{WebUtility.UrlEncode(user.Id)}/{WebUtility.UrlEncode(messageType)}/{slot.Slot}", new StringContent(payload, Encoding.UTF8, "application/json"));
        await ReadActionResponseAsync(response, "Update invite message failed.");
        return slot.Slot;
    }
    public async Task<VrChatNotificationListResult> GetNotificationsAsync(PageInput input)
    {
        var limit = Math.Clamp(input.Limit <= 0 ? 100 : input.Limit, 1, 100);
        var offset = Math.Max(0, input.Offset);
        using var response = await _client.GetAsync($"auth/user/notifications?n={limit}&offset={offset}");
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"VRChat notifications returned {(int)response.StatusCode}.");
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
        var notifications = new List<VrChatNotificationSummary>();
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in doc.RootElement.EnumerateArray()) notifications.Add(ReadNotification(item));
        }
        return new VrChatNotificationListResult(notifications, notifications.Count == limit);
    }
    public async Task<object> AcceptNotificationAsync(string notificationId)
    {
        if (string.IsNullOrWhiteSpace(notificationId)) throw new InvalidOperationException("Notification not found.");
        using var response = await _client.PutAsync($"auth/user/notifications/{WebUtility.UrlEncode(notificationId)}/accept", null);
        return await ReadActionResponseAsync(response, "Accept notification failed.");
    }
    public async Task<object> DeleteNotificationAsync(string notificationId)
    {
        if (string.IsNullOrWhiteSpace(notificationId)) throw new InvalidOperationException("Notification not found.");
        using var response = await _client.PutAsync($"auth/user/notifications/{WebUtility.UrlEncode(notificationId)}/hide", null);
        var json = await response.Content.ReadAsStringAsync();
        if (response.IsSuccessStatusCode) return ParseActionResponse(json);

        using var deleteResponse = await _client.DeleteAsync($"auth/user/notifications/{WebUtility.UrlEncode(notificationId)}");
        var deleteJson = await deleteResponse.Content.ReadAsStringAsync();
        if (deleteResponse.IsSuccessStatusCode || deleteResponse.StatusCode == HttpStatusCode.NotFound) return ParseActionResponse(deleteJson);

        var message = TryReadErrorMessage(deleteJson);
        if (string.IsNullOrWhiteSpace(message)) message = TryReadErrorMessage(json);
        throw new InvalidOperationException(string.IsNullOrWhiteSpace(message) ? $"Decline notification failed. VRChat returned {(int)deleteResponse.StatusCode}." : message);
    }
    private static string CleanInviteMessageType(string? type)
    {
        var value = (type ?? "").Trim();
        return value is "message" or "response" or "request" or "requestResponse" ? value : "message";
    }
    public async Task<VrChatWorldSearchResult> SearchWorldsAsync(WorldSearchInput input)
    {
        var query = (input.Query ?? "").Trim();
        var limit = Math.Clamp(input.Limit <= 0 ? 50 : input.Limit, 1, 100);
        var offset = Math.Max(0, input.Offset);
        var mode = (input.Mode ?? "").Trim().ToLowerInvariant();
        var pathBase = mode switch
        {
            "active" => "worlds/active",
            "recent" => "worlds/recent",
            "favorites" => "worlds/favorites",
            _ => "worlds"
        };
        var sort = string.IsNullOrWhiteSpace(input.Sort) ? "popularity" : input.Sort.Trim();
        var order = string.IsNullOrWhiteSpace(input.Order) ? "descending" : input.Order.Trim();
        var parameters = new List<string>
        {
            "featured=false",
            $"sort={WebUtility.UrlEncode(sort)}",
            $"order={WebUtility.UrlEncode(order)}",
            $"n={limit}",
            $"offset={offset}"
        };
        if (string.Equals(sort, "random", StringComparison.OrdinalIgnoreCase))
        {
            parameters.Add("includeInstances=partial");
        }
        if (!string.IsNullOrWhiteSpace(query)) parameters.Add($"search={WebUtility.UrlEncode(query)}");
        if (!string.IsNullOrWhiteSpace(input.ReleaseStatus)) parameters.Add($"releaseStatus={WebUtility.UrlEncode(input.ReleaseStatus.Trim())}");
        var path = $"{pathBase}?{string.Join("&", parameters)}";
        using var response = await _client.GetAsync(path);
        var json = await response.Content.ReadAsStringAsync();
        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            await Task.Delay(650);
            using var retry = await _client.GetAsync(path);
            json = await retry.Content.ReadAsStringAsync();
            if (retry.StatusCode == HttpStatusCode.Forbidden) return new VrChatWorldSearchResult([], false);
            if (!retry.IsSuccessStatusCode) throw new InvalidOperationException($"VRChat worlds returned {(int)retry.StatusCode}.");
        }
        else if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"VRChat worlds returned {(int)response.StatusCode}.");
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
        var worlds = new List<VrChatWorldSummary>();
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                worlds.Add(ReadWorld(item));
            }
        }
        return new VrChatWorldSearchResult(worlds, worlds.Count == limit);
    }
    public async Task<VrChatWorldSearchResult> GetFavoriteWorldsAsync(PageInput input)
    {
        var limit = Math.Clamp(input.Limit <= 0 ? 100 : input.Limit, 1, 100);
        var offset = Math.Max(0, input.Offset);
        var worlds = new List<VrChatWorldSummary>();
        while (true)
        {
            using var response = await _client.GetAsync($"favorites?type=world&n={limit}&offset={offset}");
            var json = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"VRChat favorite worlds returned {(int)response.StatusCode}.");
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) break;
            var count = doc.RootElement.GetArrayLength();
            if (count == 0) break;
            var favorites = doc.RootElement.EnumerateArray()
                .Select(item => new
                {
                    Id = ReadString(item, "favoriteId") ?? "",
                    Tags = ReadStringArray(item, "tags"),
                    RawJson = JsonSerializer.Serialize(item, ProgramJson.Options)
                })
                .Where(item => item.Id.StartsWith("wrld_", StringComparison.OrdinalIgnoreCase))
                .ToList();
            using var gate = new SemaphoreSlim(8);
            var tasks = favorites.Select(async favorite =>
            {
                await gate.WaitAsync();
                try
                {
                    var world = await GetWorldAsync(favorite.Id);
                    return world with { FavoriteTags = favorite.Tags };
                }
                catch
                {
                    return new VrChatWorldSummary(favorite.Id, favorite.Id, "", "", "", 0, 0, "", FavoriteTags: favorite.Tags, RawJson: favorite.RawJson);
                }
                finally
                {
                    gate.Release();
                }
            });
            worlds.AddRange(await Task.WhenAll(tasks));
            if (count < limit) break;
            offset += count;
            if (input.Offset > 0) break;
        }
        return new VrChatWorldSearchResult(worlds, input.Offset > 0 && worlds.Count == limit);
    }
    public async Task<VrChatFavoriteGroupsResult> GetFavoriteWorldGroupsAsync(PageInput input)
    {
        var limit = Math.Clamp(input.Limit <= 0 ? 100 : input.Limit, 1, 100);
        var startOffset = Math.Max(0, input.Offset);
        var currentUser = await GetCurrentUserAsync();
        var favoriteLimits = await GetFavoriteLimitsAsync();
        var groupLimit = HasSupporterTag(currentUser) ? favoriteLimits.WorldGroupLimit : DefaultWorldFavoriteGroupLimit;
        var perGroupLimit = favoriteLimits.WorldPerGroupLimit;
        var groups = new List<VrChatFavoriteGroupSummary>();
        var offset = startOffset;
        while (true)
        {
            var owner = string.IsNullOrWhiteSpace(currentUser.Id) ? "" : $"&ownerId={WebUtility.UrlEncode(currentUser.Id)}";
            using var response = await _client.GetAsync($"favorite/groups?n={limit}&offset={offset}{owner}");
            var json = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"VRChat favorite groups returned {(int)response.StatusCode}.");
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) break;
            var count = doc.RootElement.GetArrayLength();
            if (count == 0) break;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var type = ReadString(item, "type") ?? "";
                var name = ReadString(item, "name") ?? "";
                if (!type.Contains("world", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("worlds", StringComparison.OrdinalIgnoreCase)) continue;
                groups.Add(new VrChatFavoriteGroupSummary(
                    ReadString(item, "id") ?? "",
                    name,
                    ReadString(item, "displayName") ?? ReadString(item, "name") ?? "Favorite Worlds",
                    type,
                    ReadString(item, "visibility") ?? "",
                    JsonSerializer.Serialize(item, ProgramJson.Options)));
            }
            if (count < limit) break;
            offset += count;
            if (input.Offset > 0) break;
        }
        return new VrChatFavoriteGroupsResult(groups, input.Offset > 0 && groups.Count == limit, groupLimit, perGroupLimit);
    }

    public async Task<VrChatFavoriteGroupsResult> GetFavoriteFriendGroupsAsync(PageInput input)
    {
        var limit = Math.Clamp(input.Limit <= 0 ? 100 : input.Limit, 1, 100);
        var startOffset = Math.Max(0, input.Offset);
        var currentUser = await GetCurrentUserAsync();
        var favoriteLimits = await GetFavoriteLimitsAsync();
        var groupLimit = HasSupporterTag(currentUser) ? favoriteLimits.FriendGroupLimit : DefaultFriendFavoriteGroupLimit;
        var perGroupLimit = favoriteLimits.FriendPerGroupLimit;
        var groups = new List<VrChatFavoriteGroupSummary>();
        var offset = startOffset;
        while (true)
        {
            var owner = string.IsNullOrWhiteSpace(currentUser.Id) ? "" : $"&ownerId={WebUtility.UrlEncode(currentUser.Id)}";
            using var response = await _client.GetAsync($"favorite/groups?n={limit}&offset={offset}{owner}");
            var json = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"VRChat favorite groups returned {(int)response.StatusCode}.");
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) break;
            var count = doc.RootElement.GetArrayLength();
            if (count == 0) break;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var type = ReadString(item, "type") ?? "";
                var name = ReadString(item, "name") ?? "";
                if (!type.Contains("friend", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("friends", StringComparison.OrdinalIgnoreCase)) continue;
                groups.Add(new VrChatFavoriteGroupSummary(
                    ReadString(item, "id") ?? "",
                    name,
                    ReadString(item, "displayName") ?? ReadString(item, "name") ?? "Favorite Friends",
                    type,
                    ReadString(item, "visibility") ?? "",
                    JsonSerializer.Serialize(item, ProgramJson.Options)));
            }
            if (count < limit) break;
            offset += count;
            if (input.Offset > 0) break;
        }
        return new VrChatFavoriteGroupsResult(groups, input.Offset > 0 && groups.Count == limit, groupLimit, perGroupLimit);
    }

    public async Task<object> AddFavoriteWorldAsync(WorldFavoriteInput input)
    {
        var worldId = input.Id?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(worldId)) throw new InvalidOperationException("World not found.");
        var tag = input.Tag?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(tag))
        {
            var group = (await GetFavoriteWorldGroupsAsync(new PageInput(100, 0))).Groups.FirstOrDefault();
            tag = !string.IsNullOrWhiteSpace(group?.Name) ? group.Name : "worlds1";
        }
        var payload = JsonSerializer.Serialize(new { type = "world", favoriteId = worldId, tags = new[] { tag } });
        using var response = await SendFavoriteRequestWithRateLimitRetryAsync(() => new HttpRequestMessage(HttpMethod.Post, "favorites") { Content = new StringContent(payload, Encoding.UTF8, "application/json") });
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.Conflict) throw new InvalidOperationException($"VRChat favorite world returned {(int)response.StatusCode}.");
        return new { worldId, tag };
    }
    public async Task<object> RemoveFavoriteWorldAsync(string worldId)
    {
        if (string.IsNullOrWhiteSpace(worldId)) throw new InvalidOperationException("World not found.");
        using var response = await SendFavoriteRequestWithRateLimitRetryAsync(() => new HttpRequestMessage(HttpMethod.Get, $"favorites?type=world&n=100&offset=0"));
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"VRChat favorite worlds returned {(int)response.StatusCode}.");
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
        var favoriteId = "";
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if ((ReadString(item, "favoriteId") ?? "").Equals(worldId, StringComparison.OrdinalIgnoreCase))
                {
                    favoriteId = ReadString(item, "id") ?? "";
                    break;
                }
            }
        }
        if (string.IsNullOrWhiteSpace(favoriteId)) return new { skipped = true, worldId };
        using var deleteResponse = await SendFavoriteRequestWithRateLimitRetryAsync(() => new HttpRequestMessage(HttpMethod.Delete, $"favorites/{WebUtility.UrlEncode(favoriteId)}"));
        if (!deleteResponse.IsSuccessStatusCode && deleteResponse.StatusCode != HttpStatusCode.NotFound) throw new InvalidOperationException($"VRChat unfavorite world returned {(int)deleteResponse.StatusCode}.");
        return new { worldId };
    }
    public async Task<VrChatWorldSummary> GetWorldDetailAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("World not found.");
        try
        {
            return await GetWorldAsync(id);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("VRChat world returned 404", StringComparison.OrdinalIgnoreCase))
        {
            return new VrChatWorldSummary(
                id.Trim(),
                "World unavailable",
                "",
                "VRChat no longer returned details for this world.",
                "",
                0,
                0,
                "unavailable",
                Unavailable: true);
        }
    }
    public async Task<object> OpenWorldAsync(WorldLaunchInput input)
    {
        var target = !string.IsNullOrWhiteSpace(input.Location)
            ? input.Location.Trim()
            : !string.IsNullOrWhiteSpace(input.InstanceId)
                ? $"{input.WorldId.Trim()}:{input.InstanceId.Trim()}"
                : input.WorldId.Trim();
        if (string.IsNullOrWhiteSpace(target)) throw new InvalidOperationException("World instance not found.");

        var worldId = string.IsNullOrWhiteSpace(input.WorldId) ? ParseWorldId(target) : input.WorldId.Trim();
        var instanceId = ParseInstanceId(target, worldId);
        var currentUser = await GetCurrentUserAsync();
        if (string.IsNullOrWhiteSpace(currentUser.Id)) throw new InvalidOperationException("VRChat user not found.");
        if (string.IsNullOrWhiteSpace(worldId)) throw new InvalidOperationException("World not found.");
        if (string.IsNullOrWhiteSpace(instanceId)) throw new InvalidOperationException("Choose a specific instance to join.");

        using var response = await _client.PostAsync($"invite/myself/to/{WebUtility.UrlEncode(worldId)}:{WebUtility.UrlEncode(instanceId)}", null);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync();
            var message = TryReadErrorMessage(body);
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(message) ? $"World invite returned {(int)response.StatusCode}." : message);
        }
        return new { ok = true, target, instanceId, method = "self-invite" };
    }
    public async Task<object> CreateWorldInstanceAsync(WorldInstanceCreateInput input)
    {
        var worldId = input.WorldId?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(worldId)) throw new InvalidOperationException("World not found.");
        var currentUser = await GetCurrentUserAsync();
        if (string.IsNullOrWhiteSpace(currentUser.Id)) throw new InvalidOperationException("VRChat user not found.");
        var inviteCurrentInstanceFriends = input.InviteCurrentInstanceFriends;
        var previousLocation = inviteCurrentInstanceFriends ? await GetCurrentLocationAsync() : null;
        var friendsToInvite = inviteCurrentInstanceFriends
            ? await FriendsInLocationAsync(previousLocation?.Location ?? "", previousLocation?.WorldId ?? "", previousLocation?.InstanceId ?? "")
            : [];
        var mode = (input.Type ?? "private").Trim().ToLowerInvariant().Replace("_", "-").Replace(" ", "-");
        var region = CleanInstanceRegion(input.Region);
        var body = mode switch
        {
            "public" => new Dictionary<string, object?> { ["worldId"] = worldId, ["type"] = "public", ["region"] = region },
            "friends-plus" or "friends+" or "hidden" => new Dictionary<string, object?> { ["worldId"] = worldId, ["type"] = "hidden", ["region"] = region, ["ownerId"] = currentUser.Id },
            "friends" => new Dictionary<string, object?> { ["worldId"] = worldId, ["type"] = "friends", ["region"] = region, ["ownerId"] = currentUser.Id },
            "invite-plus" or "invite+" => new Dictionary<string, object?> { ["worldId"] = worldId, ["type"] = "private", ["region"] = region, ["ownerId"] = currentUser.Id, ["canRequestInvite"] = true },
            _ => new Dictionary<string, object?> { ["worldId"] = worldId, ["type"] = "private", ["region"] = region, ["ownerId"] = currentUser.Id }
        };
        using var response = await _client.PostAsync("instances", new StringContent(JsonSerializer.Serialize(body, ProgramJson.Options), Encoding.UTF8, "application/json"));
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            var message = TryReadErrorMessage(json);
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(message) ? $"Create instance returned {(int)response.StatusCode}." : message);
        }
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        var instanceId = ReadString(doc.RootElement, "instanceId") ?? ReadString(doc.RootElement, "id") ?? "";
        if (string.IsNullOrWhiteSpace(instanceId)) throw new InvalidOperationException("VRChat created the instance but did not return an instance ID.");
        await OpenWorldAsync(new WorldLaunchInput(worldId, instanceId, $"{worldId}:{instanceId}"));
        var inviteResults = inviteCurrentInstanceFriends
            ? await InviteFriendsToInstanceAsync(friendsToInvite, worldId, instanceId)
            : new FriendInstanceInviteResult(0, 0, 0, []);
        return new { ok = true, worldId, instanceId, location = $"{worldId}:{instanceId}", type = mode, region, method = inviteCurrentInstanceFriends ? "create-self-invite-and-friend-invites" : "create-and-self-invite", friendInvites = inviteResults };
    }
    private async Task<List<VrChatFriendSummary>> FriendsInLocationAsync(string location, string worldId, string instanceId)
    {
        var targetWorldId = string.IsNullOrWhiteSpace(worldId) ? ParseWorldId(location) : worldId.Trim();
        var targetInstanceId = string.IsNullOrWhiteSpace(instanceId) ? ParseInstanceId(location, targetWorldId) : instanceId.Trim();
        if (string.IsNullOrWhiteSpace(targetWorldId) || string.IsNullOrWhiteSpace(targetInstanceId)) return [];
        var friends = (await GetFriendsAsync(new PageInput(100, 0))).Friends;
        return friends
            .Where(friend => FriendIsInLocation(friend, targetWorldId, targetInstanceId))
            .Where(friend => !string.IsNullOrWhiteSpace(friend.Id))
            .GroupBy(friend => friend.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(friend => friend.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
    private static bool FriendIsInLocation(VrChatFriendSummary friend, string worldId, string instanceId)
    {
        var friendLocation = friend.Location?.Trim() ?? "";
        var friendWorldId = string.IsNullOrWhiteSpace(friend.WorldId) ? ParseWorldId(friendLocation) : friend.WorldId.Trim();
        var friendInstanceId = ParseInstanceId(friendLocation, friendWorldId);
        return !string.IsNullOrWhiteSpace(friendWorldId)
            && !string.IsNullOrWhiteSpace(friendInstanceId)
            && friendWorldId.Equals(worldId, StringComparison.OrdinalIgnoreCase)
            && friendInstanceId.Equals(instanceId, StringComparison.OrdinalIgnoreCase);
    }
    private async Task<FriendInstanceInviteResult> InviteFriendsToInstanceAsync(List<VrChatFriendSummary> friends, string worldId, string instanceId)
    {
        var sent = 0;
        var failed = 0;
        var failures = new List<string>();
        var targetInstanceId = string.IsNullOrWhiteSpace(worldId) || instanceId.StartsWith("wrld_", StringComparison.OrdinalIgnoreCase)
            ? instanceId
            : $"{worldId}:{instanceId}";
        foreach (var friend in friends)
        {
            try
            {
                await InviteUserAsync(new InviteUserInput(friend.Id, targetInstanceId, 0));
                sent++;
                await Task.Delay(250);
            }
            catch (Exception ex)
            {
                failed++;
                failures.Add($"{(string.IsNullOrWhiteSpace(friend.DisplayName) ? friend.Id : friend.DisplayName)}: {ex.Message}");
            }
        }
        return new FriendInstanceInviteResult(friends.Count, sent, failed, failures);
    }
    public async Task<VrChatSessionState> SetHomeWorldAsync(string worldId)
    {
        worldId = worldId.Trim();
        if (string.IsNullOrWhiteSpace(worldId)) throw new InvalidOperationException("World not found.");
        var current = await GetCurrentUserAsync();
        if (string.IsNullOrWhiteSpace(current.Id)) throw new InvalidOperationException("Not signed in.");
        var payload = JsonSerializer.Serialize(new { homeLocation = worldId }, ProgramJson.Options);
        using var response = await _client.PutAsync($"users/{WebUtility.UrlEncode(current.Id)}", new StringContent(payload, Encoding.UTF8, "application/json"));
        await ReadActionResponseAsync(response, "Set home world failed.");
        return await GetSessionAsync();
    }
    private static string CleanInstanceRegion(string? value)
    {
        var region = (value ?? "use").Trim().ToLowerInvariant();
        return region is "us" or "usw" or "use" or "eu" or "jp" ? region : "use";
    }
    public async Task<List<AvatarInput>> GetUploadedAvatarsAsync()
    {
        return (await GetUserUploadedAvatarsAsync("me")).Avatars;
    }
    private async Task<List<AvatarInput>> ReadPagedAvatarsFromFirstWorkingPathAsync(IEnumerable<string> pathBases, string label)
    {
        foreach (var pathBase in pathBases)
        {
            var avatars = new List<AvatarInput>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var offset = 0;
            const int pageSize = 100;
            var worked = false;
            while (true)
            {
                var separator = pathBase.Contains('?') ? "&" : "?";
                using var response = await _client.GetAsync($"{pathBase}{separator}n={pageSize}&offset={offset}&sort=updated&order=descending");
                var json = await response.Content.ReadAsStringAsync();
                if (!response.IsSuccessStatusCode)
                {
                    if (!worked && IsEndpointProbeFailure(response.StatusCode)) break;
                    throw new InvalidOperationException($"{label} returned {(int)response.StatusCode}.");
                }
                worked = true;
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) break;
                var count = doc.RootElement.GetArrayLength();
                if (count == 0) break;
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    var avatar = ReadAvatar(item);
                    if (!string.IsNullOrWhiteSpace(avatar.AvatarId) && seen.Add(avatar.AvatarId))
                    {
                        avatar.Source = "vrchat-uploaded";
                        avatars.Add(avatar);
                    }
                }
                if (count < pageSize) break;
                offset += count;
            }
            if (worked) return avatars;
        }
        return [];
    }
    private async Task<List<VrChatWorldSummary>> ReadPagedWorldsFromFirstWorkingPathAsync(IEnumerable<string> pathBases, string label)
    {
        foreach (var pathBase in pathBases)
        {
            var worlds = new List<VrChatWorldSummary>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var offset = 0;
            const int pageSize = 100;
            var worked = false;
            while (true)
            {
                var separator = pathBase.Contains('?') ? "&" : "?";
                using var response = await _client.GetAsync($"{pathBase}{separator}n={pageSize}&offset={offset}&sort=updated&order=descending");
                var json = await response.Content.ReadAsStringAsync();
                if (!response.IsSuccessStatusCode)
                {
                    if (!worked && IsEndpointProbeFailure(response.StatusCode)) break;
                    throw new InvalidOperationException($"{label} returned {(int)response.StatusCode}.");
                }
                worked = true;
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) break;
                var count = doc.RootElement.GetArrayLength();
                if (count == 0) break;
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    var world = ReadWorld(item);
                    if (!string.IsNullOrWhiteSpace(world.Id) && seen.Add(world.Id)) worlds.Add(world);
                }
                if (count < pageSize) break;
                offset += count;
            }
            if (worked) return worlds;
        }
        return [];
    }
    private async Task<List<VrChatFriendSummary>> ReadPagedFriendsFromFirstWorkingPathAsync(IEnumerable<string> pathBases, string label)
    {
        foreach (var pathBase in pathBases)
        {
            var friends = new List<VrChatFriendSummary>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var offset = 0;
            const int pageSize = 100;
            var worked = false;
            while (true)
            {
                var separator = pathBase.Contains('?') ? "&" : "?";
                using var response = await _client.GetAsync($"{pathBase}{separator}n={pageSize}&offset={offset}");
                var json = await response.Content.ReadAsStringAsync();
                if (!response.IsSuccessStatusCode)
                {
                    if (!worked && IsEndpointProbeFailure(response.StatusCode)) break;
                    throw new InvalidOperationException($"{label} returned {(int)response.StatusCode}.");
                }
                worked = true;
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) break;
                var count = doc.RootElement.GetArrayLength();
                if (count == 0) break;
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    var friend = ReadFriend(item);
                    if (!string.IsNullOrWhiteSpace(friend.Id) && seen.Add(friend.Id)) friends.Add(friend);
                }
                if (count < pageSize) break;
                offset += count;
            }
            if (worked) return friends;
        }
        return [];
    }
    private static bool IsEndpointProbeFailure(HttpStatusCode status) =>
        status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound;
    public async Task<object> SelectAvatarAsync(string id)
    {
        id = id.Trim();
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("Avatar ID is missing.");
        using var response = await _client.PutAsync($"avatars/{WebUtility.UrlEncode(id)}/select", null);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.NotFound || body.Contains("not found", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("That avatar appears to be deleted or unavailable.");
            }

            if (response.StatusCode == HttpStatusCode.Forbidden || body.Contains("private", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("That avatar is private or unavailable.");
            }

            throw new InvalidOperationException("VRChat could not equip that avatar.");
        }
        var returnedAvatarId = TryReadSelectedAvatarId(body);
        if (!string.IsNullOrWhiteSpace(returnedAvatarId) && !returnedAvatarId.Equals(id, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"VRChat selected a different avatar than requested ({returnedAvatarId}).");
        }

        return new { id, accepted = true };
    }
    public async Task<object> AddFavoriteAvatarAsync(VrChatFavoriteChangeInput input)
    {
        var tag = SyncTagFromGroupId(input.GroupId);
        if (string.IsNullOrWhiteSpace(input.AvatarId) || string.IsNullOrWhiteSpace(tag)) return new { skipped = true };
        var payload = JsonSerializer.Serialize(new { type = "avatar", favoriteId = input.AvatarId, tags = new[] { tag } });
        using var response = await SendFavoriteRequestWithRateLimitRetryAsync(() => new HttpRequestMessage(HttpMethod.Post, "favorites") { Content = new StringContent(payload, Encoding.UTF8, "application/json") });
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.Conflict) throw new InvalidOperationException($"VRChat favorite add returned {(int)response.StatusCode}.");
        _favoriteRateLimitGate.PaceMutation();
        await VerifyFavoriteAvatarStateAsync(tag, input.AvatarId, true, "VRChat accepted the favorite request, but the avatar did not appear in that favorite group.");
        return new { input.AvatarId, tag, confirmed = true };
    }
    public async Task<object> RemoveFavoriteAvatarAsync(VrChatFavoriteChangeInput input)
    {
        var tag = SyncTagFromGroupId(input.GroupId);
        if (string.IsNullOrWhiteSpace(input.AvatarId) || string.IsNullOrWhiteSpace(tag)) return new { skipped = true };
        var import = await GetFavoriteAvatarsAsync();
        var favoriteId = import.Avatars.FirstOrDefault(x => x.GroupTag == tag && x.Avatar.AvatarId == input.AvatarId)?.Avatar.RemoteFavoriteId;
        if (string.IsNullOrWhiteSpace(favoriteId)) return new { skipped = true };
        using var response = await SendFavoriteRequestWithRateLimitRetryAsync(() => new HttpRequestMessage(HttpMethod.Delete, $"favorites/{WebUtility.UrlEncode(favoriteId)}"));
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound) throw new InvalidOperationException($"VRChat favorite remove returned {(int)response.StatusCode}.");
        _favoriteRateLimitGate.PaceMutation();
        await VerifyFavoriteAvatarStateAsync(tag, input.AvatarId, false, "VRChat accepted the unfavorite request, but the avatar is still in that favorite group.");
        return new { input.AvatarId, tag, confirmed = true };
    }
    public async Task<VrChatFavoriteRecompileResult> RecompileFavoriteAvatarGroupAsync(string groupId, IReadOnlyList<string> avatarIds, Action<SyncedAvatarOrderProgress>? progress = null)
    {
        var tag = SyncTagFromGroupId(groupId);
        if (string.IsNullOrWhiteSpace(tag)) throw new InvalidOperationException("That is not a synced VRChat favorite group.");
        var uniqueAvatarIds = avatarIds
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var existing = await GetFavoriteAvatarRefsAsync(tag);
        var existingFavorites = existing
            .Where(x => !string.IsNullOrWhiteSpace(x.RemoteFavoriteId))
            .ToList();
        var currentIds = existingFavorites
            .Select(x => x.AvatarId?.Trim() ?? "")
            .ToList();
        var unchangedTail = 0;
        while (unchangedTail < currentIds.Count
            && unchangedTail < uniqueAvatarIds.Count
            && !string.IsNullOrWhiteSpace(currentIds[currentIds.Count - unchangedTail - 1])
            && currentIds[currentIds.Count - unchangedTail - 1].Equals(
                uniqueAvatarIds[uniqueAvatarIds.Count - unchangedTail - 1],
                StringComparison.OrdinalIgnoreCase))
        {
            unchangedTail++;
        }

        // VRChat has no reorder endpoint. Its favorites list is ordered by
        // favorite recency, so removing and re-adding only the changed prefix
        // produces the requested order while preserving an unchanged tail.
        var removeFavorites = existingFavorites
            .Take(Math.Max(0, currentIds.Count - unchangedTail))
            .ToList();
        var addAvatarIds = uniqueAvatarIds.Take(Math.Max(0, uniqueAvatarIds.Count - unchangedTail)).ToList();
        var removeTotal = removeFavorites.Count;
        progress?.Invoke(new SyncedAvatarOrderProgress(groupId, "unfavorite", "Unfavoriting existing avatars...", 0, removeTotal));
        var removed = 0;
        foreach (var favorite in removeFavorites)
        {
            using var response = await SendFavoriteRequestWithRateLimitRetryAsync(() => new HttpRequestMessage(HttpMethod.Delete, $"favorites/{WebUtility.UrlEncode(favorite.RemoteFavoriteId)}"));
            if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound) throw new InvalidOperationException($"VRChat favorite clear returned {(int)response.StatusCode}.");
            removed++;
            progress?.Invoke(new SyncedAvatarOrderProgress(groupId, "unfavorite", "Unfavoriting existing avatars...", removed, removeTotal));
            _favoriteRateLimitGate.PaceMutation();
        }

        progress?.Invoke(new SyncedAvatarOrderProgress(groupId, "refavorite", "Unfavoriting finished. Refavoriting avatars...", 0, addAvatarIds.Count));
        var added = 0;
        foreach (var avatarId in addAvatarIds.AsEnumerable().Reverse())
        {
            var payload = JsonSerializer.Serialize(new { type = "avatar", favoriteId = avatarId, tags = new[] { tag } });
            using var response = await SendFavoriteRequestWithRateLimitRetryAsync(() => new HttpRequestMessage(HttpMethod.Post, "favorites") { Content = new StringContent(payload, Encoding.UTF8, "application/json") });
            if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.Conflict) throw new InvalidOperationException($"VRChat favorite add returned {(int)response.StatusCode}.");
            added++;
            progress?.Invoke(new SyncedAvatarOrderProgress(groupId, "refavorite", "Refavoriting avatars...", added, addAvatarIds.Count));
            _favoriteRateLimitGate.PaceMutation();
        }

        var finalRefs = await GetFavoriteAvatarRefsAsync(tag);
        var finalOrder = finalRefs.Select(x => x.AvatarId).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        var finalSet = finalOrder.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var expectedSet = uniqueAvatarIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!finalSet.SetEquals(expectedSet))
        {
            var missing = expectedSet.Where(x => !finalSet.Contains(x)).Take(3).ToList();
            var extra = finalSet.Where(x => !expectedSet.Contains(x)).Take(3).ToList();
            var parts = new List<string>();
            if (missing.Count > 0) parts.Add($"missing {string.Join(", ", missing)}");
            if (extra.Count > 0) parts.Add($"extra {string.Join(", ", extra)}");
            throw new InvalidOperationException($"VRChat accepted the synced group rebuild, but verification failed ({string.Join("; ", parts)}).");
        }
        if (!finalOrder.SequenceEqual(uniqueAvatarIds, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("VRChat accepted the synced group update, but the saved order did not match. The previous group backup is available.");

        return new VrChatFavoriteRecompileResult(tag, removed, added);
    }
    public async Task<VrChatFavoriteImport> GetFavoriteAvatarsAsync()
    {
        var groupResult = await GetFavoriteAvatarGroupsAsync();
        var groups = groupResult.Groups;
        var avatars = new List<VrChatGroupedAvatar>();
        var deletedAvatars = new List<VrChatGroupedAvatar>();
        foreach (var group in groups)
        {
            var favoriteRefs = await GetFavoriteAvatarRefsAsync(group.Tag);
            var favoriteOrder = favoriteRefs
                .Select((favorite, index) => new { favorite.AvatarId, Index = index })
                .Where(x => !string.IsNullOrWhiteSpace(x.AvatarId))
                .GroupBy(x => x.AvatarId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(x => x.Key, x => x.First().Index, StringComparer.OrdinalIgnoreCase);
            var groupAvatars = new List<VrChatGroupedAvatar>();
            var groupDeletedAvatars = new List<VrChatGroupedAvatar>();
            var detailedAvatarIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var offset = 0;
            while (true)
            {
                using var response = await _client.GetAsync($"avatars/favorites?n=100&offset={offset}&tag={WebUtility.UrlEncode(group.Tag)}");
                var json = await response.Content.ReadAsStringAsync();
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"VRChat avatar favorites returned {(int)response.StatusCode} for {group.Tag}.");
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) break;

                var count = doc.RootElement.GetArrayLength();
                if (count == 0) break;

                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    var avatar = ReadAvatar(item);
                    avatar.RemoteFavoriteId = ReadString(item, "favoriteId") ?? "";
                    var releaseStatus = ReadString(item, "releaseStatus") ?? "";
                    if (IsUnavailableAvatarStatus(releaseStatus))
                    {
                        avatar.ReleaseStatus = ArchivedReleaseStatus(releaseStatus);
                        groupDeletedAvatars.Add(new VrChatGroupedAvatar(group.Tag, avatar));
                    }
                    else
                    {
                        if (!string.IsNullOrWhiteSpace(avatar.AvatarId))
                        {
                            detailedAvatarIds.Add(avatar.AvatarId);
                        }
                        groupAvatars.Add(new VrChatGroupedAvatar(group.Tag, avatar));
                    }
                }

                if (count < 100) break;
                offset += count;
            }

            foreach (var favorite in favoriteRefs.Where(x => !detailedAvatarIds.Contains(x.AvatarId)))
            {
                AvatarInput? checkedAvatar = null;
                try
                {
                    checkedAvatar = await FetchAvatarAsync(favorite.AvatarId);
                    checkedAvatar.RemoteFavoriteId = favorite.RemoteFavoriteId;
                }
                catch
                {
                }

                if (checkedAvatar is not null && !IsUnavailableAvatarStatus(checkedAvatar.ReleaseStatus))
                {
                    detailedAvatarIds.Add(checkedAvatar.AvatarId);
                    groupAvatars.Add(new VrChatGroupedAvatar(group.Tag, checkedAvatar));
                    continue;
                }

                groupDeletedAvatars.Add(new VrChatGroupedAvatar(group.Tag, checkedAvatar ?? new AvatarInput
                {
                    AvatarId = favorite.AvatarId,
                    Name = favorite.AvatarId,
                    ReleaseStatus = "deleted",
                    SourceUrl = $"https://vrchat.com/home/avatar/{favorite.AvatarId}",
                    Source = "vrchat-deleted",
                    RemoteFavoriteId = favorite.RemoteFavoriteId,
                    RawJson = JsonSerializer.Serialize(favorite, ProgramJson.Options)
                }));
            }
            avatars.AddRange(groupAvatars
                .Select((item, fallback) => new { item, fallback })
                .OrderBy(x => favoriteOrder.TryGetValue(x.item.Avatar.AvatarId, out var order) ? order : int.MaxValue)
                .ThenBy(x => x.fallback)
                .Select(x => x.item));
            deletedAvatars.AddRange(groupDeletedAvatars
                .Select((item, fallback) => new { item, fallback })
                .OrderBy(x => favoriteOrder.TryGetValue(x.item.Avatar.AvatarId, out var order) ? order : int.MaxValue)
                .ThenBy(x => x.fallback)
                .Select(x => x.item));
        }
        return new VrChatFavoriteImport(groups, avatars, deletedAvatars, groupResult.FavoriteGroupLimit);
    }
    private async Task<List<VrChatFavoriteRef>> GetFavoriteAvatarRefsAsync(string tag)
    {
        var refs = new List<VrChatFavoriteRef>();
        var offset = 0;
        while (true)
        {
            using var response = await SendFavoriteRequestWithRateLimitRetryAsync(() => new HttpRequestMessage(HttpMethod.Get, $"favorites?type=avatar&n=100&offset={offset}&tag={WebUtility.UrlEncode(tag)}"));
            if (!response.IsSuccessStatusCode) break;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (doc.RootElement.ValueKind != JsonValueKind.Array) break;

            var count = doc.RootElement.GetArrayLength();
            if (count == 0) break;

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var avatarId = ReadString(item, "favoriteId") ?? "";
                if (!avatarId.StartsWith("avtr_", StringComparison.OrdinalIgnoreCase)) continue;
                refs.Add(new VrChatFavoriteRef(avatarId, ReadString(item, "id") ?? ""));
            }

            if (count < 100) break;
            offset += count;
        }

        return refs;
    }
    private async Task VerifyFavoriteAvatarStateAsync(string tag, string avatarId, bool shouldExist, string failureMessage)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            if (attempt > 0) await Task.Delay(1000);
            var refs = await GetFavoriteAvatarRefsAsync(tag);
            var exists = refs.Any(x => x.AvatarId.Equals(avatarId, StringComparison.OrdinalIgnoreCase));
            if (exists == shouldExist) return;
        }
        throw new InvalidOperationException(failureMessage);
    }
    private async Task<HttpResponseMessage> SendFavoriteRequestWithRateLimitRetryAsync(Func<HttpRequestMessage> createRequest)
    {
        for (var attempt = 0; ; attempt++)
        {
            await _favoriteRateLimitGate.WaitAsync();
            var response = await _client.SendAsync(createRequest());
            _favoriteRateLimitGate.Observe(response.Headers, response.StatusCode, attempt);
            if (response.StatusCode != HttpStatusCode.TooManyRequests || attempt >= 4)
            {
                return response;
            }

            response.Dispose();
        }
    }
    private async Task<(List<VrChatRemoteGroup> Groups, int FavoriteGroupLimit)> GetFavoriteAvatarGroupsAsync()
    {
        var currentUser = await GetCurrentUserAsync();
        var groupLimit = HasSupporterTag(currentUser)
            ? await GetFavoriteGroupLimitAsync("avatar", DefaultAvatarFavoriteGroupLimit)
            : DefaultAvatarFavoriteGroupLimit;
        var groups = Enumerable.Range(1, groupLimit)
            .Select(i => new VrChatRemoteGroup($"avatars{i}", DefaultAvatarGroupName(i), i - 1))
            .ToDictionary(x => x.Tag, StringComparer.OrdinalIgnoreCase);

        var nextCustomOrder = groups.Count;
        var offset = 0;
        while (true)
        {
            var cacheBust = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            using var request = new HttpRequestMessage(HttpMethod.Get, $"favorite/groups?n=100&offset={offset}&ownerId={WebUtility.UrlEncode(currentUser.Id)}&_={cacheBust}");
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
            request.Headers.Pragma.ParseAdd("no-cache");
            using var response = await _client.SendAsync(request);
            if (!response.IsSuccessStatusCode) break;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (doc.RootElement.ValueKind != JsonValueKind.Array) break;

            var count = doc.RootElement.GetArrayLength();
            if (count == 0) break;

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (!string.Equals(ReadString(item, "type"), "avatar", StringComparison.OrdinalIgnoreCase)) continue;
                var tag = (ReadString(item, "name") ?? ReadString(item, "tag") ?? "").Trim();
                if (string.IsNullOrWhiteSpace(tag)) continue;
                var displayName = (ReadString(item, "displayName") ?? "").Trim();
                if (string.IsNullOrWhiteSpace(displayName)) displayName = DefaultAvatarGroupName(ReadAvatarGroupOrder(tag) + 1);
                var order = ReadAvatarGroupOrder(tag);
                if (order < 0) order = nextCustomOrder++;
                groups[tag] = new VrChatRemoteGroup(tag, displayName, order);
            }

            if (count < 100) break;
            offset += count;
        }

        foreach (var group in groups.Values.ToList())
        {
            var displayName = await GetFavoriteAvatarGroupDisplayNameAsync(group.Tag, currentUser.Id, group.DisplayName);
            groups[group.Tag] = group with { DisplayName = displayName };
        }

        return (groups.Values.OrderBy(x => x.SortOrder).ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase).ToList(), groupLimit);
    }
    private async Task<string> GetFavoriteAvatarGroupDisplayNameAsync(string tag, string ownerId, string fallback)
    {
        if (string.IsNullOrWhiteSpace(tag) || string.IsNullOrWhiteSpace(ownerId)) return fallback;
        try
        {
            var cacheBust = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            using var request = new HttpRequestMessage(HttpMethod.Get, $"favorite/group/avatar/{WebUtility.UrlEncode(tag)}/{WebUtility.UrlEncode(ownerId)}?_={cacheBust}");
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
            request.Headers.Pragma.ParseAdd("no-cache");
            using var response = await _client.SendAsync(request);
            if (!response.IsSuccessStatusCode) return fallback;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return fallback;
            var displayName = (ReadString(doc.RootElement, "displayName") ?? "").Trim();
            return string.IsNullOrWhiteSpace(displayName) ? fallback : displayName;
        }
        catch
        {
            return fallback;
        }
    }
    private async Task<int> GetFavoriteGroupLimitAsync(string favoriteType, int defaultLimit)
    {
        var limits = await GetFavoriteLimitsAsync();
        return favoriteType.Equals("world", StringComparison.OrdinalIgnoreCase) ? limits.WorldGroupLimit
            : favoriteType.Equals("friend", StringComparison.OrdinalIgnoreCase) ? limits.FriendGroupLimit
            : favoriteType.Equals("avatar", StringComparison.OrdinalIgnoreCase) ? limits.AvatarGroupLimit
            : defaultLimit;
    }
    private static VrChatFavoriteLimits ReadFavoriteLimits(JsonElement root)
    {
        var defaults = VrChatFavoriteLimits.Default;
        var maxGroups = root.TryGetProperty("maxFavoriteGroups", out var groups) ? groups : default;
        var maxPerGroup = root.TryGetProperty("maxFavoritesPerGroup", out var perGroup) ? perGroup : default;
        return new VrChatFavoriteLimits(
            ReadLimit(maxGroups, "avatar", defaults.AvatarGroupLimit, 1, 24),
            ReadLimit(maxGroups, "world", defaults.WorldGroupLimit, 1, 24),
            ReadLimit(maxGroups, "friend", defaults.FriendGroupLimit, 1, 24),
            ReadLimit(maxPerGroup, "avatar", defaults.AvatarPerGroupLimit, 1, 1000),
            ReadLimit(maxPerGroup, "world", defaults.WorldPerGroupLimit, 1, 1000),
            ReadLimit(maxPerGroup, "friend", defaults.FriendPerGroupLimit, 1, 1000));
    }
    private static int ReadLimit(JsonElement parent, string name, int fallback, int min, int max)
    {
        if (parent.ValueKind == JsonValueKind.Object &&
            parent.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out var limit) &&
            limit > 0)
        {
            return Math.Clamp(limit, min, max);
        }
        return fallback;
    }
    private static bool HasSupporterTag(VrChatUserSummary user)
    {
        return (user.Tags ?? "")
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(tag => tag.Contains("system_supporter", StringComparison.OrdinalIgnoreCase) || tag.Contains("supporter", StringComparison.OrdinalIgnoreCase));
    }
    private static int ReadAvatarGroupOrder(string tag)
    {
        var match = System.Text.RegularExpressions.Regex.Match(tag, @"^avatars(?<index>\d+)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success && int.TryParse(match.Groups["index"].Value, out var index) ? Math.Max(0, index - 1) : -1;
    }
    private static string DefaultAvatarGroupName(int index) => index <= 1 ? "Favorite Avatars" : $"VRC+ Avatars {index - 1}";
    private async Task<VrChatUserSummary> GetCurrentUserAsync(bool includeProfile = false)
    {
        using var response = await _client.GetAsync("auth/user");
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("Not signed in.");
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var user = ReadUser(doc.RootElement);
        return includeProfile ? await EnrichUserProfileAsync(user) : user;
    }
    private async Task<VrChatUserSummary> EnrichUserProfileAsync(VrChatUserSummary user)
    {
        if (string.IsNullOrWhiteSpace(user.Id)) return user;
        var profile = await GetPublicProfileAsync(user.Id);
        return profile is null ? user : MergePublicProfileIntoUser(user, profile.Value);
    }
    private async Task<JsonElement?> GetPublicProfileAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        try
        {
            using var response = await _client.GetAsync($"profile/{WebUtility.UrlEncode(id.Trim())}");
            if (!response.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return doc.RootElement.Clone();
        }
        catch
        {
            return null;
        }
    }
    private static VrChatUserSummary MergePublicProfileIntoUser(VrChatUserSummary user, JsonElement profile)
    {
        var representedGroup = profile.TryGetProperty("representedGroup", out var group) && group.ValueKind == JsonValueKind.Object ? group : default;
        var hasGroup = representedGroup.ValueKind == JsonValueKind.Object;
        var bio = ReadString(profile, "bio");
        var hasBioLinks = profile.TryGetProperty("bioLinks", out _);
        var bioLinks = ReadStringArray(profile, "bioLinks");
        var pronouns = ReadString(profile, "pronouns");
        var iconUrl = ReadString(profile, "iconUrl");
        var currentAvatarId = ReadString(profile, "currentAvatar") ?? ReadString(profile, "currentAvatarId");
        var currentAvatarImageUrl = ReadString(profile, "currentAvatarImageUrl");
        var currentAvatarThumbnailImageUrl = ReadString(profile, "currentAvatarThumbnailImageUrl");
        return user with
        {
            CurrentAvatarId = string.IsNullOrWhiteSpace(currentAvatarId) ? user.CurrentAvatarId : currentAvatarId,
            CurrentAvatarImageUrl = string.IsNullOrWhiteSpace(currentAvatarImageUrl) ? user.CurrentAvatarImageUrl : currentAvatarImageUrl,
            CurrentAvatarThumbnailImageUrl = string.IsNullOrWhiteSpace(currentAvatarThumbnailImageUrl) ? user.CurrentAvatarThumbnailImageUrl : currentAvatarThumbnailImageUrl,
            Bio = bio is not null ? bio : user.Bio,
            BioLinks = hasBioLinks ? bioLinks : user.BioLinks,
            Pronouns = pronouns is not null ? pronouns : user.Pronouns,
            ProfileImageUrl = string.IsNullOrWhiteSpace(iconUrl) ? user.ProfileImageUrl : iconUrl,
            UserIcon = string.IsNullOrWhiteSpace(iconUrl) ? user.UserIcon : iconUrl,
            RepresentedGroupId = hasGroup ? ReadString(representedGroup, "id") ?? user.RepresentedGroupId : user.RepresentedGroupId,
            RepresentedGroupName = hasGroup ? ReadString(representedGroup, "name") ?? user.RepresentedGroupName : user.RepresentedGroupName,
            RepresentedGroupShortCode = hasGroup ? ReadString(representedGroup, "shortCode") ?? user.RepresentedGroupShortCode : user.RepresentedGroupShortCode,
            RepresentedGroupMemberCount = hasGroup ? ProfileValue(representedGroup, "memberCount", user.RepresentedGroupMemberCount) : user.RepresentedGroupMemberCount,
            RepresentedGroupImageUrl = hasGroup ? ReadString(representedGroup, "iconUrl") ?? ReadString(representedGroup, "bannerUrl") ?? user.RepresentedGroupImageUrl : user.RepresentedGroupImageUrl
        };
    }
    private static VrChatFriendSummary MergePublicProfileIntoFriend(VrChatFriendSummary friend, JsonElement profile)
    {
        var representedGroup = profile.TryGetProperty("representedGroup", out var group) && group.ValueKind == JsonValueKind.Object ? group : default;
        var hasGroup = representedGroup.ValueKind == JsonValueKind.Object;
        var bio = ReadString(profile, "bio");
        var hasBioLinks = profile.TryGetProperty("bioLinks", out _);
        var bioLinks = ReadStringArray(profile, "bioLinks");
        var pronouns = ReadString(profile, "pronouns");
        var iconUrl = ReadString(profile, "iconUrl");
        var trustTags = ReadStringArray(profile, "trustTags");
        var currentAvatarId = ReadString(profile, "currentAvatar") ?? ReadString(profile, "currentAvatarId");
        var currentAvatarName = ReadString(profile, "currentAvatarName");
        var currentAvatarImageUrl = ReadString(profile, "currentAvatarImageUrl");
        var currentAvatarThumbnailImageUrl = ReadString(profile, "currentAvatarThumbnailImageUrl");
        var tags = string.Join(", ", new[] { friend.Tags, trustTags }.Where(value => !string.IsNullOrWhiteSpace(value)).SelectMany(value => value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)).Distinct(StringComparer.OrdinalIgnoreCase));
        return friend with
        {
            CurrentAvatarId = string.IsNullOrWhiteSpace(currentAvatarId) ? friend.CurrentAvatarId : currentAvatarId,
            CurrentAvatarName = string.IsNullOrWhiteSpace(currentAvatarName) ? friend.CurrentAvatarName : currentAvatarName,
            CurrentAvatarImageUrl = string.IsNullOrWhiteSpace(currentAvatarImageUrl) ? friend.CurrentAvatarImageUrl : currentAvatarImageUrl,
            CurrentAvatarThumbnailImageUrl = string.IsNullOrWhiteSpace(currentAvatarThumbnailImageUrl) ? friend.CurrentAvatarThumbnailImageUrl : currentAvatarThumbnailImageUrl,
            Bio = bio is not null ? bio : friend.Bio,
            BioLinks = hasBioLinks ? bioLinks : friend.BioLinks,
            Pronouns = pronouns is not null ? pronouns : friend.Pronouns,
            ImageUrl = string.IsNullOrWhiteSpace(iconUrl) ? friend.ImageUrl : iconUrl,
            ProfileImageUrl = string.IsNullOrWhiteSpace(iconUrl) ? friend.ProfileImageUrl : iconUrl,
            UserIcon = string.IsNullOrWhiteSpace(iconUrl) ? friend.UserIcon : iconUrl,
            Tags = string.IsNullOrWhiteSpace(tags) ? friend.Tags : tags,
            AgeVerificationStatus = ReadString(profile, "ageVerificationStatus") ?? friend.AgeVerificationStatus,
            RepresentedGroupId = hasGroup ? ReadString(representedGroup, "id") ?? friend.RepresentedGroupId : friend.RepresentedGroupId,
            RepresentedGroupName = hasGroup ? ReadString(representedGroup, "name") ?? friend.RepresentedGroupName : friend.RepresentedGroupName,
            RepresentedGroupShortCode = hasGroup ? ReadString(representedGroup, "shortCode") ?? friend.RepresentedGroupShortCode : friend.RepresentedGroupShortCode,
            RepresentedGroupMemberCount = hasGroup ? ProfileValue(representedGroup, "memberCount", friend.RepresentedGroupMemberCount) : friend.RepresentedGroupMemberCount,
            RepresentedGroupImageUrl = hasGroup ? ReadString(representedGroup, "iconUrl") ?? ReadString(representedGroup, "bannerUrl") ?? friend.RepresentedGroupImageUrl : friend.RepresentedGroupImageUrl
        };
    }
    private static string ProfileValue(JsonElement root, string name, string fallback)
    {
        var value = ReadString(root, name) ?? ReadValueString(root, name);
        return string.IsNullOrWhiteSpace(value) ? fallback : value;
    }
    private static string CleanProfileStatus(string? status, string fallback)
    {
        var value = (status ?? "").Trim().ToLowerInvariant().Replace("_", " ").Replace("-", " ");
        return value switch
        {
            "active" => "active",
            "join me" => "join me",
            "joinme" => "join me",
            "ask me" => "ask me",
            "askme" => "ask me",
            "busy" => "busy",
            _ => string.IsNullOrWhiteSpace(fallback) ? "active" : fallback
        };
    }
    private async Task<VrChatWorldSummary> GetWorldAsync(string worldId)
    {
        using var response = await _client.GetAsync($"worlds/{WebUtility.UrlEncode(worldId)}");
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"VRChat world returned {(int)response.StatusCode}.");
        using var doc = JsonDocument.Parse(json);
        var world = ReadWorld(doc.RootElement);
        return await EnrichWorldInstanceGroupsAsync(world);
    }
    private async Task<VrChatWorldSummary> EnrichWorldInstanceGroupsAsync(VrChatWorldSummary world)
    {
        var instances = world.Instances;
        if (instances is null || instances.Count == 0) return world;
        var groupIds = instances.Select(x => x.GroupId).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToList();
        if (groupIds.Count == 0) return world;
        var names = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var gate = new SemaphoreSlim(3);
        var tasks = groupIds.Select(async id =>
        {
            await gate.WaitAsync();
            try
            {
                var name = await GetGroupNameAsync(id);
                if (!string.IsNullOrWhiteSpace(name)) names[id] = name;
            }
            catch { }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks);
        if (names.Count == 0) return world;
        return world with
        {
            Instances = instances.Select(instance => !string.IsNullOrWhiteSpace(instance.GroupId) && names.TryGetValue(instance.GroupId, out var name)
                ? instance with { GroupName = name }
                : instance).ToList()
        };
    }
    private async Task<string> GetGroupNameAsync(string groupId)
    {
        using var response = await _client.GetAsync($"groups/{WebUtility.UrlEncode(groupId)}");
        if (!response.IsSuccessStatusCode) return "";
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return ReadString(doc.RootElement, "name") ?? ReadString(doc.RootElement, "shortCode") ?? "";
    }
    private static async Task<object> ReadActionResponseAsync(HttpResponseMessage response, string fallback)
    {
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            var message = TryReadErrorMessage(json);
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(message) ? $"{fallback} VRChat returned {(int)response.StatusCode}." : message);
        }
        return ParseActionResponse(json);
    }
    private static object ParseActionResponse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new { ok = true };
        try
        {
            using var doc = JsonDocument.Parse(json);
            return JsonSerializer.Deserialize<object>(doc.RootElement.GetRawText(), ProgramJson.Options) ?? new { ok = true };
        }
        catch
        {
            return new { ok = true, body = json };
        }
    }
    private static string TryReadSelectedAvatarId(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return ReadString(root, "currentAvatar") ??
                   ReadString(root, "currentAvatarId") ??
                   (root.TryGetProperty("currentAvatar", out var avatar) && avatar.ValueKind == JsonValueKind.Object ? ReadString(avatar, "id") : null) ??
                   "";
        }
        catch
        {
            return "";
        }
    }
    private static string ParseInstanceId(string target, string worldId)
    {
        var value = target?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(value)) return "";
        var colon = value.IndexOf(':');
        if (colon >= 0 && colon + 1 < value.Length) return value[(colon + 1)..].Trim();
        var trimmedWorld = worldId?.Trim() ?? "";
        if (!string.IsNullOrWhiteSpace(trimmedWorld) && value.StartsWith(trimmedWorld, StringComparison.OrdinalIgnoreCase))
        {
            return value[trimmedWorld.Length..].TrimStart(':');
        }
        return value.StartsWith("wrld_", StringComparison.OrdinalIgnoreCase) ? "" : value;
    }
    private static string FullInstanceLocation(string location, string worldId, string instanceId)
    {
        var value = location?.Trim() ?? "";
        if (value.StartsWith("wrld_", StringComparison.OrdinalIgnoreCase) && value.Contains(':')) return value;
        var world = string.IsNullOrWhiteSpace(worldId) ? ParseWorldId(value) : worldId.Trim();
        var instance = string.IsNullOrWhiteSpace(instanceId) ? ParseInstanceId(value, world) : instanceId.Trim();
        return string.IsNullOrWhiteSpace(world) || string.IsNullOrWhiteSpace(instance) ? value : $"{world}:{instance}";
    }
    private static bool IsInvalidInviteLocation(string location)
    {
        var value = location?.Trim() ?? "";
        return string.IsNullOrWhiteSpace(value)
            || value.Equals("offline", StringComparison.OrdinalIgnoreCase)
            || value.Equals("private", StringComparison.OrdinalIgnoreCase)
            || value.Equals("hidden", StringComparison.OrdinalIgnoreCase)
            || !value.StartsWith("wrld_", StringComparison.OrdinalIgnoreCase)
            || !value.Contains(':');
    }
    private static string ParseWorldId(string location)
    {
        var value = location?.Trim() ?? "";
        if (!value.StartsWith("wrld_", StringComparison.OrdinalIgnoreCase)) return "";
        var colon = value.IndexOf(':');
        return colon > 0 ? value[..colon] : value;
    }
    private static string TryReadErrorMessage(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.Object) return ReadString(error, "message")?.Trim('"') ?? "";
                if (error.ValueKind == JsonValueKind.String) return error.GetString() ?? "";
            }
            return ReadString(doc.RootElement, "message")?.Trim('"') ?? "";
        }
        catch
        {
            return "";
        }
    }
    private static VrChatUserSummary ReadUser(JsonElement root) => new(
        ReadString(root, "id") ?? "",
        ReadString(root, "displayName") ?? "",
        ReadString(root, "currentAvatar") ?? "",
        ReadString(root, "currentAvatarImageUrl") ?? "",
        ReadString(root, "currentAvatarThumbnailImageUrl") ?? "",
        ReadString(root, "status") ?? "",
        ReadString(root, "statusDescription") ?? "",
        ReadString(root, "location") ?? "",
        ReadString(root, "worldId") ?? "",
        ReadString(root, "instanceId") ?? "",
        ReadHomeWorldId(root),
        ReadString(root, "bio") ?? "",
        ReadString(root, "date_joined") ?? ReadString(root, "dateJoined") ?? "",
        ReadString(root, "last_login") ?? ReadString(root, "lastLogin") ?? "",
        ReadString(root, "developerType") ?? "",
        ReadStringArray(root, "tags"),
        ReadStringArray(root, "bioLinks"),
        ReadString(root, "pronouns") ?? "",
        ReadString(root, "profileImageUrl") ?? ReadString(root, "profilePicture") ?? "",
        ReadString(root, "userIcon") ?? "",
        ReadString(root, "profilePicOverride") ?? "",
        ReadString(root, "profilePicOverrideThumbnail") ?? "",
        JsonSerializer.Serialize(root, ProgramJson.Options));
    private static VrChatFriendSummary ReadFriend(JsonElement root, bool? endpointOnline = null)
    {
        var location = ReadString(root, "location") ?? "";
        var worldId = ReadString(root, "worldId") ?? "";
        if (string.IsNullOrWhiteSpace(worldId) && location.StartsWith("wrld_", StringComparison.OrdinalIgnoreCase))
        {
            var colon = location.IndexOf(':');
                worldId = colon > 0 ? location[..colon] : location;
        }
        var state = ReadString(root, "state") ?? "";
        var hasJoinableLocation = !string.IsNullOrWhiteSpace(location)
            && location.StartsWith("wrld_", StringComparison.OrdinalIgnoreCase);
        var hasPrivateOnlineLocation = location.Equals("private", StringComparison.OrdinalIgnoreCase)
            || location.Equals("hidden", StringComparison.OrdinalIgnoreCase);
        var fieldOnline = state.Equals("online", StringComparison.OrdinalIgnoreCase)
            || (endpointOnline == true && state.Equals("active", StringComparison.OrdinalIgnoreCase))
            || hasJoinableLocation
            || (endpointOnline == true && hasPrivateOnlineLocation);
        var online = fieldOnline || endpointOnline == true;
        var presence = state.Equals("online", StringComparison.OrdinalIgnoreCase) || hasJoinableLocation || (endpointOnline == true && hasPrivateOnlineLocation)
            ? "online"
            : (endpointOnline == true && state.Equals("active", StringComparison.OrdinalIgnoreCase)) || endpointOnline == true
                ? "active"
                : "offline";
        var presenceSource = endpointOnline == true
            ? "friend-list-online"
            : endpointOnline == false
                ? "friend-list-offline"
                : hasJoinableLocation
                    ? "detail-location"
                    : "";
        var representedGroup = root.TryGetProperty("representedGroup", out var groupElement) && groupElement.ValueKind == JsonValueKind.Object ? groupElement : default;
        var hasRepresentedGroup = representedGroup.ValueKind == JsonValueKind.Object;
        var currentAvatarElement = root.TryGetProperty("currentAvatar", out var avatarElement) && avatarElement.ValueKind == JsonValueKind.Object ? avatarElement : default;
        var hasCurrentAvatarObject = currentAvatarElement.ValueKind == JsonValueKind.Object;
        var tags = ReadStringArray(root, "tags");
        return new VrChatFriendSummary(
            ReadString(root, "id") ?? "",
            ReadString(root, "displayName") ?? "",
            ReadString(root, "status") ?? "",
            ReadString(root, "statusDescription") ?? "",
            location,
            worldId,
            ReadString(root, "currentAvatarImageUrl") ?? ReadProfileImage(root) ?? "",
            online,
            presence,
            state,
            ReadString(root, "bio") ?? "",
            ReadString(root, "date_joined") ?? ReadString(root, "dateJoined") ?? "",
            ReadString(root, "last_login") ?? ReadString(root, "lastLogin") ?? "",
            ReadString(root, "developerType") ?? "",
            tags,
            JsonSerializer.Serialize(root, ProgramJson.Options),
            ReadString(root, "profileImageUrl") ?? ReadString(root, "profilePicture") ?? "",
            ReadString(root, "userIcon") ?? "",
            ReadString(root, "profilePicOverride") ?? "",
            ReadString(root, "profilePicOverrideThumbnail") ?? "",
            hasCurrentAvatarObject ? ReadString(currentAvatarElement, "id") ?? "" : ReadString(root, "currentAvatar") ?? ReadString(root, "currentAvatarId") ?? "",
            hasCurrentAvatarObject ? ReadString(currentAvatarElement, "name") ?? "" : ReadString(root, "currentAvatarName") ?? "",
            hasCurrentAvatarObject ? ReadString(currentAvatarElement, "imageUrl") ?? ReadString(root, "currentAvatarImageUrl") ?? "" : ReadString(root, "currentAvatarImageUrl") ?? "",
            hasCurrentAvatarObject ? ReadString(currentAvatarElement, "thumbnailImageUrl") ?? ReadString(currentAvatarElement, "imageUrl") ?? ReadString(root, "currentAvatarThumbnailImageUrl") ?? ReadString(root, "currentAvatarImageUrl") ?? "" : ReadString(root, "currentAvatarThumbnailImageUrl") ?? "",
            ReadValueString(root, "allowAvatarCopying"),
            ReadString(root, "pronouns") ?? "",
            ReadString(root, "ageVerificationStatus") ?? "",
            ReadString(root, "platform") ?? ReadString(root, "last_platform") ?? ReadString(root, "lastPlatform") ?? "",
            hasRepresentedGroup ? ReadString(representedGroup, "id") ?? "" : ReadString(root, "representedGroupId") ?? "",
            hasRepresentedGroup ? ReadString(representedGroup, "name") ?? "" : "",
            hasRepresentedGroup ? ReadString(representedGroup, "shortCode") ?? "" : "",
            hasRepresentedGroup ? ReadString(representedGroup, "memberCount") ?? ReadValueString(representedGroup, "memberCount") : "",
            hasRepresentedGroup ? ReadString(representedGroup, "iconUrl") ?? ReadString(representedGroup, "bannerUrl") ?? "" : "",
            ReadStringArray(root, "bioLinks"),
            endpointOnline.HasValue || ReadBool(root, "isFriend") || tags.Contains("friend", StringComparison.OrdinalIgnoreCase),
            ReadBool(root, "isBlocked") || ReadBool(root, "blocked") || tags.Contains("blocked", StringComparison.OrdinalIgnoreCase),
            presenceSource);
    }
    private static string ReadHomeWorldId(JsonElement root)
    {
        var location = ReadString(root, "homeLocation")
            ?? ReadString(root, "home_location")
            ?? ReadString(root, "homeWorldId")
            ?? ReadString(root, "homeWorld")
            ?? "";
        if (location.StartsWith("wrld_", StringComparison.OrdinalIgnoreCase))
        {
            var colon = location.IndexOf(':');
            return colon > 0 ? location[..colon] : location;
        }
        return "";
    }
    private static VrChatWorldSummary ReadWorld(JsonElement root)
    {
        var worldId = ReadString(root, "id") ?? "";
        return new VrChatWorldSummary(
        worldId,
        ReadString(root, "name") ?? "",
        ReadString(root, "authorName") ?? "",
        ReadString(root, "description") ?? "",
        ReadString(root, "imageUrl") ?? ReadString(root, "thumbnailImageUrl") ?? "",
        ReadInt(root, "occupants"),
        ReadInt(root, "favorites"),
        ReadString(root, "releaseStatus") ?? "",
        ReadInt(root, "capacity"),
        ReadInt(root, "visits"),
        ReadInt(root, "publicOccupants"),
        ReadInt(root, "privateOccupants"),
        ReadString(root, "created_at") ?? ReadString(root, "createdAt") ?? "",
        ReadString(root, "updated_at") ?? ReadString(root, "updatedAt") ?? "",
        JsonSerializer.Serialize(root, ProgramJson.Options),
        "",
        ReadWorldInstances(root, worldId),
        ReadString(root, "authorId") ?? "");
    }
    private static List<VrChatWorldInstanceSummary>? ReadWorldInstances(JsonElement root, string worldId)
    {
        var instances = new List<VrChatWorldInstanceSummary>();
        if (!root.TryGetProperty("instances", out var items) || items.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in items.EnumerateArray())
        {
            var id = "";
            var occupants = 0;
            if (item.ValueKind == JsonValueKind.Array)
            {
                var parts = item.EnumerateArray().ToList();
                if (parts.Count > 0 && parts[0].ValueKind is JsonValueKind.String or JsonValueKind.Number) id = parts[0].ToString();
                if (parts.Count > 1) occupants = parts[1].ValueKind == JsonValueKind.Number && parts[1].TryGetInt32(out var count) ? count : 0;
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                id = ReadString(item, "id") ?? ReadString(item, "instanceId") ?? "";
                occupants = ReadInt(item, "occupants") != 0 ? ReadInt(item, "occupants") : ReadInt(item, "users");
            }
            if (string.IsNullOrWhiteSpace(id)) continue;
            var meta = DescribeWorldInstance(id);
            instances.Add(new VrChatWorldInstanceSummary(id, string.IsNullOrWhiteSpace(worldId) ? id : $"{worldId}:{id}", occupants, meta.Type, meta.Region, meta.IsLocked, meta.IsAgeRestricted, meta.GroupId, ""));
        }
        return instances.OrderByDescending(instance => instance.Occupants).ThenBy(instance => instance.Id, StringComparer.OrdinalIgnoreCase).ToList();
    }
    private static (string Type, string Region, bool IsLocked, bool IsAgeRestricted, string GroupId) DescribeWorldInstance(string id)
    {
        var value = id ?? "";
        var lower = value.ToLowerInvariant();
        var type = lower.Contains("group(") ? "Group"
            : lower.Contains("friends(") ? "Friends"
            : lower.Contains("hidden(") ? "Friends+"
            : lower.Contains("private(") ? "Invite"
            : "Public";
        var region = "";
        var match = System.Text.RegularExpressions.Regex.Match(value, @"~region\((?<region>[^)]+)\)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (match.Success) region = match.Groups["region"].Value.ToUpperInvariant();
        var groupId = "";
        var groupMatch = System.Text.RegularExpressions.Regex.Match(value, @"~group\((?<groupId>grp_[^)]+)\)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (groupMatch.Success) groupId = groupMatch.Groups["groupId"].Value;
        var locked = type != "Public" || lower.Contains("canrequestinvite") || lower.Contains("nonce(");
        var ageRestricted = lower.Contains("age") || lower.Contains("18+");
        return (type, region, locked, ageRestricted, groupId);
    }
    private static VrChatNotificationSummary ReadNotification(JsonElement root) => new(
        ReadString(root, "id") ?? ReadString(root, "notificationId") ?? "",
        ReadString(root, "type") ?? ReadString(root, "notificationType") ?? "",
        ReadString(root, "senderUserId") ?? ReadString(root, "senderId") ?? ReadString(root, "userId") ?? "",
        ReadString(root, "senderUsername") ?? ReadString(root, "senderName") ?? ReadString(root, "displayName") ?? "",
        ReadNotificationMessage(root),
        ReadString(root, "created_at") ?? ReadString(root, "createdAt") ?? "",
        ReadBool(root, "seen") || ReadBool(root, "isSeen"),
        JsonSerializer.Serialize(root, ProgramJson.Options));
    private static string ReadNotificationMessage(JsonElement root)
    {
        foreach (var name in new[] { "message", "details", "inviteMessage", "requestMessage", "responseMessage", "data", "content" })
        {
            if (!root.TryGetProperty(name, out var value)) continue;
            var text = ReadNotificationValue(value);
            if (!string.IsNullOrWhiteSpace(text)) return text;
        }
        return "";
    }
    private static string ReadNotificationValue(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String) return value.GetString()?.Trim() ?? "";
        if (value.ValueKind == JsonValueKind.Number || value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False) return value.ToString();
        if (value.ValueKind == JsonValueKind.Array) return string.Join(" ", value.EnumerateArray().Select(ReadNotificationValue).Where(x => !string.IsNullOrWhiteSpace(x))).Trim();
        if (value.ValueKind != JsonValueKind.Object) return "";
        foreach (var name in new[] { "message", "text", "body", "content", "details", "inviteMessage", "requestMessage", "responseMessage", "emoji", "emojiName", "emoji_name", "emojiDisplayName", "emoji_display_name", "emojiId", "emoji_id", "emojiKey", "emoji_key", "emojiShortcode", "emoji_shortcode", "sticker", "stickerName", "sticker_name", "shortcode" })
        {
            if (!value.TryGetProperty(name, out var child)) continue;
            var text = ReadNotificationValue(child);
            if (!string.IsNullOrWhiteSpace(text)) return text;
        }
        return "";
    }
    private static bool IsUnavailableAvatarStatus(string? status)
    {
        var value = status?.Trim() ?? "";
        return value.Equals("hidden", StringComparison.OrdinalIgnoreCase)
            || value.Equals("private", StringComparison.OrdinalIgnoreCase)
            || value.Equals("deleted", StringComparison.OrdinalIgnoreCase)
            || value.Equals("unavailable", StringComparison.OrdinalIgnoreCase);
    }
    private static string ArchivedReleaseStatus(string? status)
    {
        var value = status?.Trim() ?? "";
        return value.Equals("private", StringComparison.OrdinalIgnoreCase) || value.Equals("hidden", StringComparison.OrdinalIgnoreCase) ? "private" : "deleted";
    }
    private static AvatarInput ReadAvatar(JsonElement root)
    {
        var id = ReadString(root, "id") ?? "";
        return new AvatarInput
        {
            AvatarId = id, Name = ReadString(root, "name") ?? id, Description = ReadString(root, "description") ?? "", AuthorId = ReadString(root, "authorId") ?? "",
            AuthorName = ReadString(root, "authorName") ?? "", ImageUrl = ReadString(root, "imageUrl") ?? "", ThumbnailImageUrl = ReadString(root, "thumbnailImageUrl") ?? ReadString(root, "imageUrl") ?? "",
            ReleaseStatus = ReadString(root, "releaseStatus") ?? "", Version = root.TryGetProperty("version", out var v) ? v.ToString() : "", Platforms = root.TryGetProperty("unityPackages", out var p) ? SummarizePackages(p) : "",
            Tags = root.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array ? string.Join(", ", tags.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x))) : "",
            SourceUrl = $"https://vrchat.com/home/avatar/{id}", RawJson = JsonSerializer.Serialize(root, ProgramJson.Options), Source = "vrchat",
            RemoteCreatedAt = ReadString(root, "created_at") ?? ReadString(root, "createdAt") ?? "",
            RemoteUpdatedAt = ReadString(root, "updated_at") ?? ReadString(root, "updatedAt") ?? ""
        };
    }
    private static string? ReadString(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static string? ReadProfileImage(JsonElement e) =>
        ReadString(e, "profilePicOverrideThumbnail")
        ?? ReadString(e, "profilePicOverride")
        ?? ReadString(e, "userIcon")
        ?? ReadString(e, "profilePicture")
        ?? ReadString(e, "profileImageUrl");
    private static int ReadInt(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var value) ? value : 0;
    private static bool ReadBool(JsonElement e, string name) => e.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.String && bool.TryParse(v.GetString(), out var parsed) && parsed));
    private static string ReadValueString(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False ? v.ToString() : "";
    private static string ReadStringArray(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return "";
        if (v.ValueKind == JsonValueKind.String) return v.GetString() ?? "";
        if (v.ValueKind != JsonValueKind.Array) return "";
        return string.Join(", ", v.EnumerateArray().Select(ReadArrayStringValue).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private static string ReadArrayStringValue(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String) return element.GetString() ?? "";
        if (element.ValueKind == JsonValueKind.Number || element.ValueKind == JsonValueKind.True || element.ValueKind == JsonValueKind.False) return element.ToString();
        if (element.ValueKind == JsonValueKind.Object)
        {
            return ReadString(element, "name")
                ?? ReadString(element, "tag")
                ?? ReadString(element, "id")
                ?? ReadString(element, "displayName")
                ?? "";
        }
        return "";
    }
    private static string ReadFullGroupShortCode(JsonElement e)
    {
        var shortCode = ReadString(e, "shortCode") ?? "";
        var discriminator = ReadString(e, "discriminator") ?? "";
        return !string.IsNullOrWhiteSpace(shortCode) && !string.IsNullOrWhiteSpace(discriminator) && !shortCode.Contains('.', StringComparison.Ordinal)
            ? $"{shortCode}.{discriminator}"
            : shortCode;
    }
    private static string SyncTagFromGroupId(string groupId) => groupId.StartsWith("vrc_", StringComparison.OrdinalIgnoreCase) ? groupId[4..] : "";
    private static string SummarizePackages(JsonElement packages) => packages.ValueKind == JsonValueKind.Array ? string.Join(", ", packages.EnumerateArray().Select(p => $"{ReadString(p, "platform") ?? "unknown"} / Unity {ReadString(p, "unityVersion") ?? ""}".Trim())) : "";
    private void SaveCookies()
    {
        var cookies = _cookies.GetCookies(ApiBase).Cast<Cookie>().Select(c => new PersistedCookie(c.Name, c.Value)).ToList();
        File.WriteAllText(_sessionPath, JsonSerializer.Serialize(new PersistedCookieSession(cookies), ProgramJson.Options));
    }
    private void LoadCookies()
    {
        if (!File.Exists(_sessionPath)) return;
        try
        {
            var session = JsonSerializer.Deserialize<PersistedCookieSession>(File.ReadAllText(_sessionPath), ProgramJson.Options);
            foreach (var cookie in session?.Cookies ?? []) _cookies.Add(ApiBase, new Cookie(cookie.Name, cookie.Value));
        }
        catch { }
    }
}

internal sealed class VrChatRateLimitGate
{
    private readonly object _gate = new();
    private DateTimeOffset _notBefore = DateTimeOffset.MinValue;

    public async Task WaitAsync()
    {
        while (true)
        {
            TimeSpan delay;
            lock (_gate)
            {
                delay = _notBefore - DateTimeOffset.UtcNow;
            }

            if (delay <= TimeSpan.Zero) return;
            await Task.Delay(delay);
        }
    }

    public void Observe(HttpResponseHeaders headers, HttpStatusCode statusCode, int attempt)
    {
        var delay = RateLimitDelay(headers, statusCode, attempt);
        if (delay > TimeSpan.Zero) Schedule(delay);
    }

    public void PaceMutation() => Schedule(TimeSpan.FromMilliseconds(750));

    private void Schedule(TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero) return;
        var target = DateTimeOffset.UtcNow + delay;
        lock (_gate)
        {
            if (target > _notBefore) _notBefore = target;
        }
    }

    private static TimeSpan RateLimitDelay(HttpResponseHeaders headers, HttpStatusCode statusCode, int attempt)
    {
        if (RetryAfterDelay(headers) is { } retryAfter) return PositiveDelay(retryAfter + TimeSpan.FromMilliseconds(250));
        if (ReadIntHeader(headers, "X-RateLimit-Remaining") is { } remaining && remaining <= 1)
        {
            if (ResetDelay(headers) is { } resetDelay) return PositiveDelay(resetDelay + TimeSpan.FromSeconds(1));
            return TimeSpan.FromSeconds(2);
        }

        return statusCode == HttpStatusCode.TooManyRequests
            ? TimeSpan.FromSeconds(Math.Min(60, 8 + attempt * 4))
            : TimeSpan.Zero;
    }

    private static TimeSpan PositiveDelay(TimeSpan delay) => delay <= TimeSpan.Zero ? TimeSpan.FromSeconds(2) : delay;

    private static TimeSpan? RetryAfterDelay(HttpResponseHeaders headers)
    {
        if (headers.RetryAfter?.Delta is { } delta) return delta;
        if (headers.RetryAfter?.Date is { } date) return date - DateTimeOffset.UtcNow;
        return null;
    }

    private static TimeSpan? ResetDelay(HttpResponseHeaders headers)
    {
        var value = ReadHeader(headers, "X-RateLimit-Reset") ?? ReadHeader(headers, "RateLimit-Reset");
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
        if (long.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var number))
        {
            if (number > 1_000_000_000_000) return DateTimeOffset.FromUnixTimeMilliseconds(number) - DateTimeOffset.UtcNow;
            if (number > 1_000_000_000) return DateTimeOffset.FromUnixTimeSeconds(number) - DateTimeOffset.UtcNow;
            return TimeSpan.FromSeconds(Math.Max(0, number));
        }

        if (DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var resetAt))
        {
            return resetAt - DateTimeOffset.UtcNow;
        }

        return null;
    }

    private static int? ReadIntHeader(HttpResponseHeaders headers, string name)
    {
        var value = ReadHeader(headers, name);
        return int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : null;
    }

    private static string? ReadHeader(HttpResponseHeaders headers, string name) =>
        headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
}

internal sealed class AvatarDatabaseClient
{
    private const string VrcxRemoteDatabaseUrl = "https://api.avtrdb.com/v3/avatar/search/vrcx";
    private const string VrcxRemoteContact = "maxismonty@gmail.com";
    private const int VrcxRemotePageSize = 50;
    private const int VrcxRemoteRandomPageCeiling = 1000;
    private const int DatabaseFullSearchPageLimit = 1000;
    private const string AvtrZipGatewayBaseUrl = "https://api.crecross.com/avatrzip/v1/";
    private const string PasDatabaseFileName = "pasavtrdb_pc.bin";
    private const string PasDatabasePrimaryUrl = "https://gist.githubusercontent.com/Prismic247/930d08f34c61e4282992cdb3afbafca0/raw/pasavtrdb.txt";
    private const string PasDatabaseBackupUrl = "https://prismic.net/vrc/pasavtrdb.txt";
    private static readonly Dictionary<string, AvatarDatabaseSearchResult> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, AllAvatarSearchSession> AllAvatarSearchSessions = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object AllAvatarSearchSessionsGate = new();
    private static readonly Dictionary<string, RemoteAvatarSearchSession> RemoteAvatarSearchSessions = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object RemoteAvatarSearchSessionsGate = new();
    private static readonly Dictionary<string, AvatarDatabaseCountResult> CountCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, AvatarDatabaseCountResult> AllAvatarCountCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object AllAvatarCountCacheGate = new();
    private static readonly Dictionary<string, AvatarDatabaseCountProgress> CountProgressCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object CountProgressGate = new();
    private static readonly Dictionary<string, AvatarInput> VrChatAvatarDetailCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object PasAuthorMatchCacheGate = new();
    private static string PasAuthorMatchCacheKey = "";
    private static HashSet<uint> PasAuthorMatchCache = new();
    private static PasDatabaseData? PasCache;
    private static readonly SemaphoreSlim QueryGate = new(1, 1);
    private static readonly object DatabaseQueryCancellationGate = new();
    private static CancellationTokenSource DatabaseQueryCancellation = new();
    private static readonly HttpClient AvtrZipHttp = CreateAvtrZipHttpClient();
    private static readonly HttpClient PasHttp = CreatePasHttpClient();
    private static readonly HttpClient VrcxRemoteHttp = CreateVrcxRemoteHttpClient();

    private sealed class AllAvatarSearchSession
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public readonly List<AvatarInput> Results = [];
        public readonly Dictionary<string, AvatarInput> ByDuplicateKey = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, bool> ProviderHasMore = new(StringComparer.OrdinalIgnoreCase)
        {
            ["avtrzip"] = true,
            ["pas"] = true,
            ["vrcx"] = true
        };
        public readonly List<string> Errors = [];
        public int NextProviderPage = 1;
        public DateTimeOffset LastUsedAt = DateTimeOffset.UtcNow;

        public void Reset()
        {
            Results.Clear();
            ByDuplicateKey.Clear();
            ProviderHasMore["avtrzip"] = true;
            ProviderHasMore["pas"] = true;
            ProviderHasMore["vrcx"] = true;
            Errors.Clear();
            NextProviderPage = 1;
        }
    }

    private sealed class RemoteAvatarSearchSession
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public readonly List<AvatarInput> Results = [];
        public readonly Dictionary<string, AvatarInput> ByDuplicateKey = new(StringComparer.OrdinalIgnoreCase);
        public int NextSourcePage = 1;
        public bool HasMore = true;
        public DateTimeOffset LastUsedAt = DateTimeOffset.UtcNow;

        public void Reset()
        {
            Results.Clear();
            ByDuplicateKey.Clear();
            NextSourcePage = 1;
            HasMore = true;
        }
    }

    public object CancelDatabaseQueries()
    {
        lock (DatabaseQueryCancellationGate)
        {
            try { DatabaseQueryCancellation.Cancel(); } catch (ObjectDisposedException) { }
        }
        return new { canceled = true };
    }

    private static CancellationToken BeginDatabaseQuery()
    {
        lock (DatabaseQueryCancellationGate)
        {
            try { DatabaseQueryCancellation.Cancel(); } catch (ObjectDisposedException) { }
            DatabaseQueryCancellation.Dispose();
            DatabaseQueryCancellation = new CancellationTokenSource();
            return DatabaseQueryCancellation.Token;
        }
    }

    public async Task<AvatarDatabaseSearchResult> SearchAsync(AvatarSearchInput input, VrChatClient? vrchat = null)
    {
        var cancellationToken = BeginDatabaseQuery();
        AvatarDatabaseSearchResult result;
        if (IsAllProvider(input)) result = await SearchAllAsync(input, vrchat, cancellationToken);
        else if (IsAvtrZipProvider(input)) result = await SearchAvtrZipAsync(ProviderSearchInput(input, "avtrzip"), vrchat, cancellationToken: cancellationToken);
        else if (IsPasProvider(input)) result = await SearchPasAsync(ProviderSearchInput(input, "pas"), vrchat, cancellationToken: cancellationToken);
        else if (string.Equals(input.Provider, "vrcneph", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The VRCNeph local avatar catalogue was removed. Use Activity for encountered avatars.");
        else
        {
            var query = input.Query?.Trim() ?? "";
            if (query.Length > 0 && query.Length < 3 && !IsAuthorIdOnlySearch(input) && !HasOptionFilter(input)) throw new InvalidOperationException("Enter at least 3 characters to search the avatar database.");
            if (!HasSearchField(input)) throw new InvalidOperationException("Enable at least one search field.");
            result = await SearchRemoteVrcxAsync(input, vrchat, cancellationToken: cancellationToken);
        }

        // Hydrate returned source cards from VRChat when available before they
        // are shown or saved to the user's library.
        cancellationToken.ThrowIfCancellationRequested();
        if (vrchat is not null) await HydrateVrChatResultsAsync(result.Results, vrchat, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsAllProvider(input)) OrderAvatarSearchResults(result.Results, input);
        return result;
    }

    public async Task<AvatarDatabaseCountResult> CountAsync(AvatarSearchInput input, VrChatClient? vrchat = null)
    {
        var cancellationToken = BeginDatabaseQuery();
        if (IsAllProvider(input)) return await CountAllAsync(input, cancellationToken);
        if (IsAvtrZipProvider(input)) return await CountAvtrZipAsync(ProviderSearchInput(input, "avtrzip"), cancellationToken);
        if (IsPasProvider(input)) return await CountPasAsync(ProviderSearchInput(input, "pas"), cancellationToken);

        var query = input.Query?.Trim() ?? "";
        if (query.Length > 0 && query.Length < 3 && !IsAuthorIdOnlySearch(input) && !HasOptionFilter(input)) throw new InvalidOperationException("Enter at least 3 characters to search the avatar database.");
        if (!HasSearchField(input)) throw new InvalidOperationException("Enable at least one search field.");
        return await CountRemoteVrcxAsync(input, vrchat, cancellationToken);
    }

    public AvatarDatabaseCountProgress CountProgress(AvatarSearchInput input)
    {
        var key = AllCountProgressKey(input);
        lock (CountProgressGate)
        {
            return CountProgressCache.TryGetValue(key, out var progress)
                ? progress
                : new AvatarDatabaseCountProgress(0, false, false);
        }
    }

    public async Task<AvatarDatabaseSearchResult> RandomAsync(AvatarSearchInput input, VrChatClient? vrchat = null)
    {
        var cancellationToken = BeginDatabaseQuery();
        // Random, random pages, and roulette use PAS only so they cannot consume
        // AVTR.zip capabilities while that source is still search-only.
        AvatarDatabaseSearchResult result;
        if (IsAllProvider(input)) result = await RandomPasAsync(input with { Provider = "pas" }, vrchat, cancellationToken);
        else if (IsPasProvider(input)) result = await RandomPasAsync(input, vrchat, cancellationToken);
        else if (IsAvtrZipProvider(input))
            throw new InvalidOperationException("AVTR.zip random selection is paused while the local catalogue is being built.");
        else
            throw new InvalidOperationException("VRCX is available for search, but is excluded from random results until it supports full-database random selection.");

        return result;
    }

    public List<DiagnosticItem> SourceDiagnostics() =>
    [
        new DiagnosticItem(
            "AVTR.zip source",
            "Remote service",
            $"Gateway: {AvtrZipGatewayBaseUrl} (verification and renewal stay server-side)",
            "info",
            true),
        new DiagnosticItem(
            "Prismic PAS source",
            "Downloaded file",
            $"Downloads from: {PasDatabasePrimaryUrl}  |  Stored locally: {PasDatabasePath()}",
            "info",
            true),
        new DiagnosticItem(
            "VRCX-compatible source",
            "Remote service",
            VrcxRemoteDatabaseUrl,
            "info",
            true),
        new DiagnosticItem(
            "Activity encounter history",
            "Local only",
            $"Stored in VRCNeph Activity data and built from VRChat output logs: {VrChatLogWatcher.LogDirectoryPath}",
            "info",
            true)
    ];

    public async Task<DatabaseSourceStatusResult> GetSourceStatusAsync()
    {
        var checks = new[]
        {
            CheckDatabaseSourceAsync("avtrzip", "AVTR.zip", async () => { await QueryAvtrZipAvatarsAsync("avatar", 1); }),
            CheckDatabaseSourceAsync("pas", "Prismic PAS", async () => { await GetRemotePasDatabaseInfoAsync(); }),
            CheckDatabaseSourceAsync("vrcx", "VRCX Remote DB", async () => { await GetRemoteVrcxStringAsync(RemoteVrcxUrl(new AvatarSearchInput("avatar", Limit: 1, Provider: "vrcx"), 1, 1)); })
        };
        return new DatabaseSourceStatusResult(await Task.WhenAll(checks));
    }

    public void RefreshLocalEncounterCache() => AppDataStore.Shared.UpsertLocalAvatarEncounters(VrChatLogWatcher.RecentAvatarEncounters());

    private static async Task<DatabaseSourceStatus> CheckDatabaseSourceAsync(string provider, string name, Func<Task> check)
    {
        try
        {
            await check();
            return new DatabaseSourceStatus(provider, name, true, "");
        }
        catch (Exception ex)
        {
            return new DatabaseSourceStatus(provider, name, false, ex.Message);
        }
    }

    public async Task<AvatarInput?> ResolveByImageAsync(AvatarImageResolveInput input, VrChatClient? vrchat = null)
    {
        var avatarId = input.AvatarId?.Trim() ?? "";
        var imageKey = ImageFileKey(input.ImageUrl);
        var name = input.Name?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(avatarId) && string.IsNullOrWhiteSpace(imageKey) && string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(input.UserId) && string.IsNullOrWhiteSpace(input.DisplayName)) return null;

        if (!string.IsNullOrWhiteSpace(avatarId))
        {
            var byId = await ResolveByAvatarIdAsync(avatarId, vrchat);
            if (byId is not null) return byId;
        }

        RefreshLocalEncounterCache();
        var local = AppDataStore.Shared.FindLocalAvatarEncounter(avatarId, input.UserId, input.DisplayName, name);
        if (local is not null)
        {
            if (vrchat is not null) await HydrateVrChatResultsAsync(new List<AvatarInput> { local }, vrchat);
            return local;
        }

        var byAuthor = await ResolveByAuthorIdAndNameAsync(input.UserId, name, avatarId, vrchat);
        if (byAuthor is not null) return byAuthor;

        foreach (var term in ResolveImageSearchTerms(imageKey, name))
        {
            AvatarInput? remote = null;
            try
            {
                remote = await ResolveRemoteVrcxAvatarByImageAsync(term, imageKey, input.ImageUrl);
            }
            catch
            {
            }

            if (remote is not null)
            {
                if (vrchat is not null) await HydrateVrChatResultsAsync(new List<AvatarInput> { remote }, vrchat);
                return remote;
            }
        }

        return null;
    }

    private async Task<AvatarInput?> ResolveByAuthorIdAndNameAsync(string userId, string name, string avatarId, VrChatClient? vrchat = null)
    {
        userId = userId.Trim();
        if (!userId.StartsWith("usr_", StringComparison.OrdinalIgnoreCase)) return null;
        var input = new AvatarSearchInput("", Limit: 50, Page: 1, AuthorId: userId, SearchAvatar: false, SearchAuthor: true, SearchDescription: false, SearchTags: false, Provider: "vrcx");
        foreach (var provider in new[] { "vrcx", "avtrzip", "pas" })
        {
            try
            {
                var result = provider switch
                {
                    "avtrzip" => await SearchAvtrZipAsync(input with { Provider = provider }, vrchat),
                    "pas" => await SearchPasAsync(input with { Provider = provider }, vrchat),
                    _ => await SearchRemoteVrcxAsync(input with { Provider = provider }, vrchat)
                };
                var match = result.Results.FirstOrDefault(avatar =>
                    (!string.IsNullOrWhiteSpace(avatarId) && (string.Equals(avatar.AvatarId, avatarId, StringComparison.OrdinalIgnoreCase) || string.Equals(avatar.Id, avatarId, StringComparison.OrdinalIgnoreCase)))
                    || (!string.IsNullOrWhiteSpace(name) && string.Equals(avatar.Name, name, StringComparison.OrdinalIgnoreCase)));
                if (match is not null)
                {
                    if (vrchat is not null) await HydrateVrChatResultsAsync(new List<AvatarInput> { match }, vrchat);
                    return match;
                }
            }
            catch
            {
            }
        }
        return null;
    }

    private async Task<AvatarInput?> ResolveByAvatarIdAsync(string avatarId, VrChatClient? vrchat = null)
    {
        if (string.IsNullOrWhiteSpace(avatarId)) return null;
        var input = new AvatarSearchInput(avatarId.Trim(), Limit: 5, Page: 1, Provider: "vrcx");
        foreach (var provider in new[] { "vrcx", "avtrzip", "pas" })
        {
            try
            {
                var result = provider switch
                {
                    "avtrzip" => await SearchAvtrZipAsync(input with { Provider = provider }, vrchat),
                    "pas" => await SearchPasAsync(input with { Provider = provider }, vrchat),
                    _ => await SearchRemoteVrcxAsync(input with { Provider = provider }, vrchat)
                };
                var match = result.Results.FirstOrDefault(avatar => string.Equals(avatar.AvatarId, avatarId, StringComparison.OrdinalIgnoreCase) || string.Equals(avatar.Id, avatarId, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    if (vrchat is not null) await HydrateVrChatResultsAsync(new List<AvatarInput> { match }, vrchat);
                    return match;
                }
            }
            catch
            {
            }
        }
        return null;
    }

    public async Task<PasUpdateStatus> GetPasUpdateStatusAsync()
    {
        var local = TryReadPasDatabaseInfo(PasDatabasePath());
        try
        {
            var remote = await GetRemotePasDatabaseInfoAsync();
            return BuildPasUpdateStatus(local, remote, PasHasRemoteUpdate(local, remote));
        }
        catch (Exception ex)
        {
            if (local is null) throw new InvalidOperationException($"Could not check the Prismic PAS database. {ex.Message}");
            return BuildPasUpdateStatus(local, null, false, $"Could not check for a Prismic PAS update. {ex.Message}");
        }
    }

    public async Task<PasUpdateStatus> UpdatePasDatabaseAsync()
    {
        await QueryGate.WaitAsync();
        try
        {
            Directory.CreateDirectory(AppPaths.DatabaseDirectory);
            var path = PasDatabasePath();
            await DownloadPasDatabaseAsync(path);
            var current = ParsePasDatabase(await File.ReadAllBytesAsync(path), path);
            PasCache = current;
            ClearAvatarDatabaseSearchCaches();
        }
        finally
        {
            QueryGate.Release();
        }

        return await GetPasUpdateStatusAsync();
    }

    private async Task<AvatarDatabaseSearchResult> SearchAllAsync(AvatarSearchInput input, VrChatClient? vrchat, CancellationToken cancellationToken)
    {
        var page = Math.Max(1, input.Page);
        var limit = Math.Clamp(input.Limit <= 0 ? 50 : input.Limit, 1, 50);
        var session = GetAllAvatarSearchSession(input, limit);
        await session.Gate.WaitAsync(cancellationToken);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (now - session.LastUsedAt >= TimeSpan.FromMinutes(3)) session.Reset();
            session.LastUsedAt = now;
        var targetCount = checked(page * limit + 1);
        var providerErrors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (session.Results.Count < targetCount && session.ProviderHasMore.Values.Any(BooleanIdentity))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var providerPage = session.NextProviderPage;
            var pageResults = new List<(string Provider, AvatarDatabaseSearchResult Result)>();
            var nextProviderHasMore = new Dictionary<string, bool>(session.ProviderHasMore, StringComparer.OrdinalIgnoreCase);

            if (nextProviderHasMore["avtrzip"])
            {
                try
                {
                    var result = await SearchAvtrZipAsync(ProviderSearchInput(input, "avtrzip") with { Page = providerPage, Limit = limit }, vrchat, fillPage: false, cancellationToken: cancellationToken);
                    pageResults.Add(("avtrzip", result));
                    nextProviderHasMore["avtrzip"] = result.HasMore;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    nextProviderHasMore["avtrzip"] = false;
                    if (providerErrors.Add("avtrzip")) session.Errors.Add($"AVTR.zip: {ex.Message}");
                }
            }

            if (nextProviderHasMore["pas"])
            {
                try
                {
                    var result = await SearchPasAsync(ProviderSearchInput(input, "pas") with { Page = providerPage, Limit = limit }, vrchat, fillPage: false, cancellationToken: cancellationToken);
                    pageResults.Add(("pas", result));
                    nextProviderHasMore["pas"] = result.HasMore;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    nextProviderHasMore["pas"] = false;
                    if (providerErrors.Add("pas")) session.Errors.Add($"Prismic PAS: {ex.Message}");
                }
            }

            if (nextProviderHasMore["vrcx"])
            {
                try
                {
                    var result = await SearchRemoteVrcxAsync(ProviderSearchInput(input, "vrcx") with { Page = providerPage, Limit = limit }, vrchat, fillPage: false, cancellationToken: cancellationToken);
                    pageResults.Add(("vrcx", result));
                    nextProviderHasMore["vrcx"] = result.HasMore;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    nextProviderHasMore["vrcx"] = false;
                    if (providerErrors.Add("vrcx")) session.Errors.Add($"VRCX: {ex.Message}");
                }
            }

            // Rank each newly discovered source-page batch once, then append it.
            // Re-sorting the whole growing prefix moved earlier results onto later
            // pages, which made paging show the same avatars more than once.
            var batch = new List<AvatarInput>();
            var batchDuplicateKeys = new Dictionary<string, AvatarInput>(StringComparer.OrdinalIgnoreCase);
            AddDedupedAvatarResults(pageResults.Select(x => x.Result), batch, batchDuplicateKeys);
            if (IsAvatarRelevanceSearch(input)) OrderAvatarSearchResults(batch, input);
            foreach (var avatar in batch) AddDedupedAvatar(avatar, session.Results, session.ByDuplicateKey);
            foreach (var provider in nextProviderHasMore) session.ProviderHasMore[provider.Key] = provider.Value;
            session.NextProviderPage++;

            if (pageResults.Count == 0) break;
            if (pageResults.All(x => x.Result.Results.Count == 0 && !x.Result.HasMore)) break;
        }

        var skip = (page - 1) * limit;
        var visiblePage = session.Results.Skip(skip).Take(limit).ToList();
        var hasMore = session.Results.Count > skip + limit || session.ProviderHasMore.Values.Any(BooleanIdentity);
        if (visiblePage.Count == 0 && session.Errors.Count >= 3) throw new InvalidOperationException(string.Join(" | ", session.Errors));
        return new AvatarDatabaseSearchResult(visiblePage, page, hasMore, DateTimeOffset.UtcNow);
        }
        finally
        {
            session.Gate.Release();
        }
    }

    private static AllAvatarSearchSession GetAllAvatarSearchSession(AvatarSearchInput input, int limit)
    {
        var key = AllSearchCacheKey(input, limit);
        lock (AllAvatarSearchSessionsGate)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var expired in AllAvatarSearchSessions
                .Where(pair => now - pair.Value.LastUsedAt >= TimeSpan.FromMinutes(3) && pair.Value.Gate.CurrentCount > 0)
                .Select(pair => pair.Key)
                .ToList())
            {
                AllAvatarSearchSessions.Remove(expired);
            }

            if (!AllAvatarSearchSessions.TryGetValue(key, out var session))
            {
                session = new AllAvatarSearchSession();
                AllAvatarSearchSessions[key] = session;
            }

            return session;
        }
    }

    private static bool IsAvatarRelevanceSearch(AvatarSearchInput input) =>
        !string.IsNullOrWhiteSpace(input.Query)
        && string.Equals(input.Sort, "relevance", StringComparison.OrdinalIgnoreCase);

    private static void OrderAvatarSearchResults(List<AvatarInput> results, AvatarSearchInput input)
    {
        if (results.Count < 2 || !IsAvatarRelevanceSearch(input)) return;

        var ordered = results
            .Select(avatar => new
            {
                Avatar = avatar,
                Score = AvatarSearchRelevanceScore(avatar, input),
                Name = NormalizeSearchOrderText(avatar.Name),
                Author = NormalizeSearchOrderText(avatar.AuthorName),
                Id = NormalizeSearchOrderText(string.IsNullOrWhiteSpace(avatar.AvatarId) ? avatar.Id : avatar.AvatarId),
                Source = NormalizeSearchOrderText(avatar.Source)
            })
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Author, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Source, StringComparer.OrdinalIgnoreCase)
            .Select(item => item.Avatar)
            .ToList();

        results.Clear();
        results.AddRange(ordered);
    }

    private static int AvatarSearchRelevanceScore(AvatarInput avatar, AvatarSearchInput input)
    {
        var avatarQuery = input.AvatarQuery?.Trim() ?? "";
        var authorQuery = input.AuthorQuery?.Trim() ?? "";
        if (!string.IsNullOrWhiteSpace(avatarQuery) || !string.IsNullOrWhiteSpace(authorQuery))
        {
            var avatarScore = 0;
            if (!string.IsNullOrWhiteSpace(avatarQuery))
            {
                if (input.SearchAvatar)
                {
                    avatarScore = Math.Max(avatarScore, ScoreAvatarSearchField(avatar.Name, avatarQuery, input.SearchMode, 6000));
                    avatarScore = Math.Max(avatarScore, ScoreAvatarSearchField(avatar.AvatarId, avatarQuery, input.SearchMode, 5200));
                    if (string.IsNullOrWhiteSpace(avatar.AvatarId)) avatarScore = Math.Max(avatarScore, ScoreAvatarSearchField(avatar.Id, avatarQuery, input.SearchMode, 5200));
                }
                if (input.SearchDescription) avatarScore = Math.Max(avatarScore, ScoreAvatarSearchField(avatar.Description, avatarQuery, input.SearchMode, 2200));
                if (input.SearchTags) avatarScore = Math.Max(avatarScore, ScoreAvatarSearchField($"{avatar.Tags} {avatar.Notes}", avatarQuery, input.SearchMode, 1800));
            }

            var authorScore = 0;
            if (!string.IsNullOrWhiteSpace(authorQuery))
            {
                var authorBase = input.ExactAuthorName ? 6200 : 4100;
                authorScore = Math.Max(authorScore, ScoreAvatarSearchField(avatar.AuthorName, authorQuery, input.SearchMode, authorBase));
                authorScore = Math.Max(authorScore, ScoreAvatarSearchField(avatar.AuthorId, authorQuery, input.SearchMode, Math.Max(3000, authorBase - 300)));
            }

            return avatarScore * 10_000 + authorScore;
        }

        var query = input.Query?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(query)) return 0;

        var score = 0;
        if (input.SearchAvatar)
        {
            score = Math.Max(score, ScoreAvatarSearchField(avatar.Name, query, input.SearchMode, 6000));
            score = Math.Max(score, ScoreAvatarSearchField(avatar.AvatarId, query, input.SearchMode, 5200));
            if (string.IsNullOrWhiteSpace(avatar.AvatarId)) score = Math.Max(score, ScoreAvatarSearchField(avatar.Id, query, input.SearchMode, 5200));
        }
        if (input.SearchAuthor)
        {
            var authorBase = input.ExactAuthorName ? 6200 : 4100;
            score = Math.Max(score, ScoreAvatarSearchField(avatar.AuthorName, query, input.SearchMode, authorBase));
            score = Math.Max(score, ScoreAvatarSearchField(avatar.AuthorId, query, input.SearchMode, Math.Max(3000, authorBase - 300)));
        }
        if (input.SearchDescription) score = Math.Max(score, ScoreAvatarSearchField(avatar.Description, query, input.SearchMode, 2200));
        if (input.SearchTags) score = Math.Max(score, ScoreAvatarSearchField($"{avatar.Tags} {avatar.Notes}", query, input.SearchMode, 1800));
        return score;
    }

    private static int ScoreAvatarSearchField(string? value, string query, string? mode, int baseScore)
    {
        var text = value?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var needle = query.Trim();
        var comparison = StringComparison.OrdinalIgnoreCase;
        var normalizedMode = NormalizeSearchMode(mode);

        if (normalizedMode == "exact") return text.Equals(needle, comparison) ? baseScore + 500 : 0;
        if (normalizedMode == "startsWith") return text.StartsWith(needle, comparison) ? baseScore + 400 : 0;
        if (normalizedMode == "endsWith") return text.EndsWith(needle, comparison) ? baseScore + 300 : 0;
        if (normalizedMode == "allWords")
        {
            var words = SearchWords(needle);
            if (words.Count == 0 || !words.All(word => text.Contains(word, comparison))) return 0;
            if (text.Equals(needle, comparison)) return baseScore + 500;
            if (text.StartsWith(needle, comparison)) return baseScore + 400;
            return baseScore + 200 + Math.Min(100, words.Count * 5);
        }

        if (text.Equals(needle, comparison)) return baseScore + 500;
        if (text.StartsWith(needle, comparison)) return baseScore + 400;
        return text.Contains(needle, comparison) ? baseScore + 200 : 0;
    }

    private static string NormalizeSearchOrderText(string? value) =>
        string.Join(" ", (value ?? "").Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    private async Task<AvatarDatabaseCountResult> CountAllAsync(AvatarSearchInput input, CancellationToken cancellationToken)
    {
        var progressKey = AllCountProgressKey(input);
        var cacheKey = progressKey + "\nall-count-v1";
        var now = DateTimeOffset.UtcNow;
        lock (AllAvatarCountCacheGate)
        {
            foreach (var expired in AllAvatarCountCache
                .Where(pair => now - pair.Value.CachedAt >= TimeSpan.FromMinutes(3))
                .Select(pair => pair.Key)
                .ToList())
            {
                AllAvatarCountCache.Remove(expired);
            }

            if (AllAvatarCountCache.TryGetValue(cacheKey, out var cached))
            {
                SetCountProgress(progressKey, cached.Total, false, true);
                return cached;
            }
        }

        if (!HasSearchField(input)) throw new InvalidOperationException("Enable at least one search field.");
        SetCountProgress(progressKey, 0, true, false);

        var errors = new List<string>();
        var uniqueIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var successfulProviders = 0;

        try
        {
            var pasInput = ProviderSearchInput(input, "pas");
            PasDatabaseData database;
            await QueryGate.WaitAsync(cancellationToken);
            try
            {
                database = await LoadPasDatabaseAsync(cancellationToken);
            }
            finally
            {
                QueryGate.Release();
            }

            var matchingAuthorIndexes = PasAuthorMatchIndexes(database, pasInput, cancellationToken);
            for (var index = 0; index < database.FileAvatarCount && matchingAuthorIndexes is not { Count: 0 }; index++)
            {
                if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (PasRecordMatches(database, index, pasInput, matchingAuthorIndexes))
                {
                    var id = DecodePasAvatarId(database, index);
                    if (!string.IsNullOrWhiteSpace(id)) uniqueIds.Add(id);
                }
                if ((index & 16383) == 0) SetCountProgress(progressKey, uniqueIds.Count, true, false);
            }
            successfulProviders++;
            SetCountProgress(progressKey, uniqueIds.Count, true, false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            errors.Add($"Prismic PAS: {ex.Message}");
        }

        try
        {
            var avtrInput = ProviderSearchInput(input, "avtrzip");
            for (var page = 1; ; page = checked(page + 1))
            {
                cancellationToken.ThrowIfCancellationRequested();
                AvtrZipSearchPage gatewayPage;
                await QueryGate.WaitAsync(cancellationToken);
                try
                {
                    gatewayPage = await QueryAvtrZipAvatarsAsync(avtrInput.Query?.Trim() ?? "", page, cancellationToken);
                }
                finally
                {
                    QueryGate.Release();
                }

                foreach (var avatar in gatewayPage.Result.Results)
                {
                    if (!AvatarMatchesSearch(avatar, avtrInput)) continue;
                    var id = string.IsNullOrWhiteSpace(avatar.AvatarId) ? avatar.Id : avatar.AvatarId;
                    if (!string.IsNullOrWhiteSpace(id)) uniqueIds.Add(id.Trim());
                }
                SetCountProgress(progressKey, uniqueIds.Count, true, false);
                if (!gatewayPage.Result.HasMore) break;
            }
            successfulProviders++;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            errors.Add($"AVTR.zip: {ex.Message}");
        }

        try
        {
            var vrcxInput = ProviderSearchInput(input, "vrcx");
            for (var page = 1; ; page = checked(page + 1))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sourceResults = await LoadRemoteVrcxAvatarsAsync(vrcxInput, page, VrcxRemotePageSize, cancellationToken);
                foreach (var avatar in sourceResults)
                {
                    if (!AvatarMatchesSearch(avatar, vrcxInput)) continue;
                    var id = string.IsNullOrWhiteSpace(avatar.AvatarId) ? avatar.Id : avatar.AvatarId;
                    if (!string.IsNullOrWhiteSpace(id)) uniqueIds.Add(id.Trim());
                }
                SetCountProgress(progressKey, uniqueIds.Count, true, false);
                if (sourceResults.Count < VrcxRemotePageSize) break;
            }
            successfulProviders++;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            errors.Add($"VRCX: {ex.Message}");
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (successfulProviders == 0)
        {
            SetCountProgress(progressKey, 0, false, true);
            throw new InvalidOperationException(string.Join(" | ", errors));
        }

        var result = new AvatarDatabaseCountResult(input.Query?.Trim() ?? "", uniqueIds.Count, DateTimeOffset.UtcNow);
        SetCountProgress(progressKey, uniqueIds.Count, false, true);
        if (errors.Count == 0)
        {
            lock (AllAvatarCountCacheGate)
            {
                foreach (var expired in AllAvatarCountCache
                    .Where(pair => DateTimeOffset.UtcNow - pair.Value.CachedAt >= TimeSpan.FromMinutes(3))
                    .Select(pair => pair.Key)
                    .ToList())
                {
                    AllAvatarCountCache.Remove(expired);
                }
                while (AllAvatarCountCache.Count >= 32)
                {
                    var oldest = AllAvatarCountCache.MinBy(pair => pair.Value.CachedAt).Key;
                    AllAvatarCountCache.Remove(oldest);
                }
                AllAvatarCountCache[cacheKey] = result;
            }
        }
        return result;
    }

    private static void SetCountProgress(string key, int discovered, bool counting, bool finished)
    {
        lock (CountProgressGate)
        {
            CountProgressCache[key] = new AvatarDatabaseCountProgress(Math.Max(0, discovered), counting, finished);
        }
    }

    private static string AllCountProgressKey(AvatarSearchInput input) =>
        $"all-count\n{input.Query?.Trim() ?? ""}\n{input.AvatarQuery?.Trim() ?? ""}\n{input.AuthorQuery?.Trim() ?? ""}\n{input.AuthorId?.Trim() ?? ""}\n{input.ExactAuthorName}\n{input.SearchAvatar}\n{input.SearchAuthor}\n{input.SearchDescription}\n{input.SearchTags}\n{input.SearchMode}\n{input.PlatformFilters}";

    private async Task<AvatarDatabaseSearchResult> RandomAllAsync(AvatarSearchInput input, VrChatClient? vrchat)
    {
        var limit = Math.Clamp(input.Limit <= 0 ? 50 : input.Limit, 1, 50);
        var unique = new List<AvatarInput>();
        var byDuplicateKey = new Dictionary<string, AvatarInput>(StringComparer.OrdinalIgnoreCase);
        var providers = await RandomProviderWeightsAsync(input);
        var requestedByProvider = providers.ToDictionary(x => x.Name, _ => 0, StringComparer.OrdinalIgnoreCase);
        for (var draw = 0; draw < limit; draw++)
        {
            var provider = PickWeightedRandomProvider(providers)
                ?? throw new InvalidOperationException("No random avatar database source is available.");
            requestedByProvider[provider.Name]++;
        }

        // Each of the 50 local slots first chooses a source by its real catalogue
        // size. Each source then chooses records from its own catalogue. Nothing is
        // substituted from PAS when AVTR.zip is selected.
        foreach (var provider in providers)
        {
            var requested = requestedByProvider[provider.Name];
            if (requested == 0) continue;
            var result = await RandomAsync(input with { Provider = provider.Name, Limit = requested }, vrchat);
            AddDedupedAvatarResults([result], unique, byDuplicateKey);
        }

        // A rare cross-source duplicate needs another draw, using the same weights
        // and excluding everything already selected. This preserves the source
        // distribution instead of silently filling the gap from one database.
        for (var attempts = 0; unique.Count < limit && attempts < limit * 4; attempts++)
        {
            var provider = PickWeightedRandomProvider(providers)
                ?? throw new InvalidOperationException("No random avatar database source is available.");
            var excluded = unique
                .Select(avatar => string.IsNullOrWhiteSpace(avatar.AvatarId) ? avatar.Id : avatar.AvatarId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Concat(input.ExcludedAvatarIds ?? [])
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var result = await RandomAsync(input with { Provider = provider.Name, Limit = 1, ExcludedAvatarIds = excluded }, vrchat);
            AddDedupedAvatarResults([result], unique, byDuplicateKey);
        }

        Shuffle(unique);
        var results = unique.Take(limit).ToList();
        if (results.Count < limit)
            throw new InvalidOperationException($"Could not collect {limit} distinct random avatars from the selected sources.");
        return new AvatarDatabaseSearchResult(results, 1, false, DateTimeOffset.UtcNow);
    }

    private static async Task<List<RandomProviderState>> RandomProviderWeightsAsync(AvatarSearchInput input)
    {
        var avtrZipWeight = 1;
        var pasWeight = 1;
        try
        {
            avtrZipWeight = Math.Max(1, (await QueryAvtrZipAvatarsAsync("", 1)).TotalCount);
        }
        catch
        {
            avtrZipWeight = 1;
        }

        try
        {
            await QueryGate.WaitAsync();
            try
            {
                pasWeight = Math.Max(1, (await LoadPasDatabaseAsync()).FileAvatarCount);
            }
            finally
            {
                QueryGate.Release();
            }
        }
        catch
        {
            pasWeight = 1;
        }

        return
        [
            new("avtrzip", "AVTR.zip", avtrZipWeight),
            new("pas", "Prismic PAS", pasWeight)
        ];
    }

    private static RandomProviderState? PickWeightedRandomProvider(List<RandomProviderState> providers)
    {
        var active = providers.Where(x => !x.Disabled).ToList();
        if (active.Count == 0) return null;
        var total = active.Sum(x => Math.Max(1, x.Weight));
        var roll = Random.Shared.Next(total);
        foreach (var provider in active)
        {
            roll -= Math.Max(1, provider.Weight);
            if (roll < 0) return provider;
        }
        return active[^1];
    }

    private sealed class RandomProviderState(string name, string label, int weight)
    {
        public string Name { get; } = name;
        public string Label { get; } = label;
        public int Weight { get; } = Math.Max(1, weight);
        public bool Disabled { get; set; }
    }

    private static async Task<AvatarDatabaseSearchResult> SearchPasAsync(AvatarSearchInput input, VrChatClient? vrchat, bool fillPage = true, CancellationToken cancellationToken = default)
    {
        var query = input.Query?.Trim() ?? "";
        if (query.Length > 0 && query.Length < 3 && !IsAuthorIdOnlySearch(input) && !HasOptionFilter(input)) throw new InvalidOperationException("Enter at least 3 characters to search the Prismic PAS database.");
        if (!HasSearchField(input)) throw new InvalidOperationException("Enable at least one search field.");
        var page = Math.Max(1, input.Page);
        var limit = Math.Clamp(input.Limit <= 0 ? 50 : input.Limit, 1, 50);
        var cacheKey = PasCacheKey(input, page, limit) + (fillPage ? "\nfilled" : "\nsource");
        if (Cache.TryGetValue(cacheKey, out var cached) && DateTimeOffset.UtcNow - cached.CachedAt < TimeSpan.FromMinutes(10))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (vrchat is not null) await HydrateVrChatResultsAsync(cached.Results, vrchat, cancellationToken);
            return cached with { CachedAt = DateTimeOffset.UtcNow };
        }

        AvatarDatabaseSearchResult result;
        await QueryGate.WaitAsync(cancellationToken);
        try
        {
            var database = await LoadPasDatabaseAsync(cancellationToken);
            result = QueryPasDatabase(database, input, page, limit, fillPage, cancellationToken);
        }
        finally
        {
            QueryGate.Release();
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (vrchat is not null) await HydrateVrChatResultsAsync(result.Results, vrchat, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        Cache[cacheKey] = result;
        return result;
    }

    private static async Task<AvatarDatabaseCountResult> CountPasAsync(AvatarSearchInput input, CancellationToken cancellationToken = default)
    {
        var query = input.Query?.Trim() ?? "";
        if (query.Length > 0 && query.Length < 3 && !IsAuthorIdOnlySearch(input) && !HasOptionFilter(input)) throw new InvalidOperationException("Enter at least 3 characters to search the Prismic PAS database.");
        if (!HasSearchField(input)) throw new InvalidOperationException("Enable at least one search field.");
        var countKey = PasCacheKey(input, 1, 50);
        if (CountCache.TryGetValue(countKey, out var cached) && DateTimeOffset.UtcNow - cached.CachedAt < TimeSpan.FromMinutes(10)) return cached;

        PasDatabaseData database;
        await QueryGate.WaitAsync(cancellationToken);
        try
        {
            database = await LoadPasDatabaseAsync(cancellationToken);
        }
        finally
        {
            QueryGate.Release();
        }

        cancellationToken.ThrowIfCancellationRequested();
        var total = CountPasDatabase(database, input, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var count = new AvatarDatabaseCountResult(query, total, DateTimeOffset.UtcNow);
        CountCache[countKey] = count;
        return count;
    }

    private static DateTimeOffset ParseDatabaseDate(string? value) =>
        DateTimeOffset.TryParse(value, out var parsed) ? parsed : DateTimeOffset.MinValue;

    private static async Task<AvatarDatabaseSearchResult> RandomPasAsync(AvatarSearchInput input, VrChatClient? vrchat, CancellationToken cancellationToken = default)
    {
        var limit = Math.Clamp(input.Limit <= 0 ? 50 : input.Limit, 1, 50);
        var excludedAvatarIds = RandomExcludedAvatarIds(input);
        List<AvatarInput> results;
        await QueryGate.WaitAsync(cancellationToken);
        try
        {
            var database = await LoadPasDatabaseAsync(cancellationToken);
            var used = new HashSet<int>();
            results = new List<AvatarInput>();
            var byDuplicateKey = new Dictionary<string, AvatarInput>(StringComparer.OrdinalIgnoreCase);
            var maxAttempts = Math.Min(database.FileAvatarCount, limit * 80);
            for (var attempts = 0; results.Count < limit && attempts < maxAttempts; attempts++)
            {
                if ((attempts & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                var index = Random.Shared.Next(database.FileAvatarCount);
                if (!used.Add(index)) continue;
                var avatar = ReadPasAvatar(database, index);
                if (IsRandomDatabaseAvatarEligible(avatar, excludedAvatarIds)) AddDedupedAvatar(avatar, results, byDuplicateKey);
            }
        }
        finally
        {
            QueryGate.Release();
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (vrchat is not null) await HydrateVrChatResultsAsync(results, vrchat, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return new AvatarDatabaseSearchResult(results.Where(avatar => IsRandomDatabaseAvatarEligible(avatar, excludedAvatarIds)).Take(limit).ToList(), 1, false, DateTimeOffset.UtcNow);
    }

    private static async Task<AvatarDatabaseSearchResult> RandomRemoteVrcxAsync(AvatarSearchInput input, VrChatClient? vrchat, CancellationToken cancellationToken = default)
    {
        var limit = Math.Clamp(input.Limit <= 0 ? 50 : input.Limit, 1, 50);
        var queryInput = input with { Query = string.IsNullOrWhiteSpace(input.Query) ? "avatar" : input.Query, Limit = VrcxRemotePageSize };
        var results = new List<AvatarInput>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var attempts = Math.Clamp((int)Math.Ceiling(limit / 10.0) + 2, 3, 7);

        for (var attempt = 0; results.Count < limit && attempt < attempts; attempt++)
        {
            var page = Random.Shared.Next(1, VrcxRemoteRandomPageCeiling + 1);
            List<AvatarInput> pageResults;
            try
            {
                pageResults = await LoadRemoteVrcxAvatarsAsync(queryInput, page, VrcxRemotePageSize, cancellationToken);
            }
            catch
            {
                continue;
            }

            if (pageResults.Count == 0) continue;
            Shuffle(pageResults);
            foreach (var avatar in pageResults.Take(12))
            {
                if (!IsRandomDatabaseAvatarEligible(avatar)) continue;
                var key = string.IsNullOrWhiteSpace(avatar.AvatarId) ? avatar.Id : avatar.AvatarId;
                if (string.IsNullOrWhiteSpace(key) || !seen.Add(key)) continue;
                results.Add(avatar);
                if (results.Count >= limit) break;
            }
        }

        if (results.Count < Math.Min(limit, 10))
        {
            for (var page = 1; results.Count < limit && page <= 8; page++)
            {
                List<AvatarInput> pageResults;
                try
                {
                pageResults = await LoadRemoteVrcxAvatarsAsync(queryInput, page, VrcxRemotePageSize, cancellationToken);
                }
                catch
                {
                    continue;
                }
                Shuffle(pageResults);
                foreach (var avatar in pageResults.Take(12))
                {
                if (!IsRandomDatabaseAvatarEligible(avatar)) continue;
                var key = string.IsNullOrWhiteSpace(avatar.AvatarId) ? avatar.Id : avatar.AvatarId;
                if (string.IsNullOrWhiteSpace(key) || !seen.Add(key)) continue;
                    results.Add(avatar);
                    if (results.Count >= limit) break;
                }
            }
        }

        Shuffle(results);
        cancellationToken.ThrowIfCancellationRequested();
        if (vrchat is not null) await HydrateVrChatResultsAsync(results, vrchat, cancellationToken);
        return new AvatarDatabaseSearchResult(results.Where(avatar => IsRandomDatabaseAvatarEligible(avatar)).Take(limit).ToList(), 1, false, DateTimeOffset.UtcNow);
    }

    private static AvatarDatabaseSearchResult QueryPasDatabase(PasDatabaseData database, AvatarSearchInput input, int page, int limit, bool fillPage, CancellationToken cancellationToken = default)
    {
        // PAS has names and authors for every row, so those two browse orders can
        // be calculated across the whole catalogue. It has no per-avatar date in
        // the file, so date sorting must not pretend the file timestamp is one.
        if (input.Sort == "createdDesc"
            && string.IsNullOrWhiteSpace(input.Query)
            && string.IsNullOrWhiteSpace(input.PlatformFilters))
        {
            return QueryPasBrowsePage(database, page, limit, cancellationToken);
        }

        var matchingAuthorIndexes = PasAuthorMatchIndexes(database, input, cancellationToken);
        if (matchingAuthorIndexes is { Count: 0 }) return new AvatarDatabaseSearchResult([], page, false, DateTimeOffset.UtcNow);

        if (input.Sort is "nameAsc" or "authorAsc" or "createdDesc")
        {
            var matchingIndexes = new List<int>();
            var start = input.Sort == "createdDesc" ? database.FileAvatarCount - 1 : 0;
            var end = input.Sort == "createdDesc" ? -1 : database.FileAvatarCount;
            var step = input.Sort == "createdDesc" ? -1 : 1;
            for (var i = start; i != end; i += step)
            {
                if ((i & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (PasRecordMatches(database, i, input, matchingAuthorIndexes)) matchingIndexes.Add(i);
            }

            if (input.Sort is "nameAsc" or "authorAsc") matchingIndexes.Sort((left, right) =>
            {
                var comparison = input.Sort switch
                {
                    "authorAsc" => string.Compare(PasAuthorName(database, left), PasAuthorName(database, right), StringComparison.OrdinalIgnoreCase),
                    _ => string.Compare(PasAvatarName(database, left), PasAvatarName(database, right), StringComparison.OrdinalIgnoreCase)
                };
                return comparison != 0
                    ? comparison
                    : string.Compare(PasAvatarName(database, left), PasAvatarName(database, right), StringComparison.OrdinalIgnoreCase);
            });

            var sortedResults = matchingIndexes.Select(index => ReadPasAvatar(database, index)).ToList();
            if (fillPage)
            {
                var unique = new List<AvatarInput>();
                var sortedDuplicateKeys = new Dictionary<string, AvatarInput>(StringComparer.OrdinalIgnoreCase);
                foreach (var avatar in sortedResults) AddDedupedAvatar(avatar, unique, sortedDuplicateKeys);
                sortedResults = unique;
            }
            var sortedSkip = (page - 1) * limit;
            return new AvatarDatabaseSearchResult(sortedResults.Skip(sortedSkip).Take(limit).ToList(), page, sortedResults.Count > sortedSkip + limit, DateTimeOffset.UtcNow);
        }

        if (!fillPage)
        {
            var sourceSkip = (page - 1) * limit;
            var seen = 0;
            var sourceResults = new List<AvatarInput>();
            for (var i = 0; i < database.FileAvatarCount; i++)
            {
                if ((i & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (!PasRecordMatches(database, i, input, matchingAuthorIndexes)) continue;
                if (seen++ < sourceSkip) continue;
                sourceResults.Add(ReadPasAvatar(database, i));
                if (sourceResults.Count > limit) break;
            }

            var sourceHasMore = sourceResults.Count > limit;
            if (sourceHasMore) sourceResults.RemoveAt(sourceResults.Count - 1);
            return new AvatarDatabaseSearchResult(sourceResults, page, sourceHasMore, DateTimeOffset.UtcNow);
        }

        var targetCount = checked(page * limit + 1);
        var results = new List<AvatarInput>();
        var byDuplicateKey = new Dictionary<string, AvatarInput>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < database.FileAvatarCount; i++)
        {
            if ((i & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (!PasRecordMatches(database, i, input, matchingAuthorIndexes)) continue;
            AddDedupedAvatar(ReadPasAvatar(database, i), results, byDuplicateKey);
            if (results.Count >= targetCount) break;
        }

        var skip = (page - 1) * limit;
        var hasMore = results.Count > skip + limit;
        return new AvatarDatabaseSearchResult(results.Skip(skip).Take(limit).ToList(), page, hasMore, DateTimeOffset.UtcNow);
    }

    private static AvatarDatabaseSearchResult QueryPasBrowsePage(PasDatabaseData database, int page, int limit, CancellationToken cancellationToken)
    {
        var skip = (page - 1) * limit;
        var firstIndex = database.FileAvatarCount - 1 - skip;
        if (firstIndex < 0)
        {
            return new AvatarDatabaseSearchResult([], page, false, DateTimeOffset.UtcNow);
        }

        // PAS does not include per-avatar creation dates. For blank browsing,
        // "Recently added" follows the observed catalogue order from the end
        // toward the beginning, where new records are placed by the importer.
        var take = Math.Min(limit, firstIndex + 1);
        var browseResults = new List<AvatarInput>(take);
        for (var offset = 0; offset < take; offset++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            browseResults.Add(ReadPasAvatar(database, firstIndex - offset));
        }

        return new AvatarDatabaseSearchResult(
            browseResults,
            page,
            database.FileAvatarCount > skip + limit,
            DateTimeOffset.UtcNow);
    }

    private static int CountPasDatabase(PasDatabaseData database, AvatarSearchInput input, CancellationToken cancellationToken = default)
    {
        var matchingAuthorIndexes = PasAuthorMatchIndexes(database, input, cancellationToken);
        if (matchingAuthorIndexes is { Count: 0 }) return 0;
        var total = 0;
        for (var i = 0; i < database.FileAvatarCount; i++)
        {
            if ((i & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (PasRecordMatches(database, i, input, matchingAuthorIndexes)) total++;
        }
        return total;
    }

    private static HashSet<uint>? PasAuthorMatchIndexes(PasDatabaseData database, AvatarSearchInput input, CancellationToken cancellationToken = default)
    {
        var query = input.AuthorQuery?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(query)) return null;

        var cacheKey = $"{database.Path}\n{database.FileDate}\n{database.FileAvatarCount}\n{query}\n{NormalizeSearchMode(input.SearchMode)}\n{input.ExactAuthorName}";
        lock (PasAuthorMatchCacheGate)
        {
            if (string.Equals(PasAuthorMatchCacheKey, cacheKey, StringComparison.OrdinalIgnoreCase)) return PasAuthorMatchCache;
        }

        var matches = new HashSet<uint>();
        for (var authorIndex = 0; authorIndex < database.AuthorNames.Length; authorIndex++)
        {
            if ((authorIndex & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (AuthorNameMatches(query, ReverseText(database.AuthorNames[authorIndex]), input)) matches.Add((uint)authorIndex);
        }

        lock (PasAuthorMatchCacheGate)
        {
            PasAuthorMatchCacheKey = cacheKey;
            PasAuthorMatchCache = matches;
            return PasAuthorMatchCache;
        }
    }

    private static bool PasRecordMatches(PasDatabaseData database, int index, AvatarSearchInput input, HashSet<uint>? matchingAuthorIndexes)
    {
        if (IsAuthorIdOnlySearch(input)) return false;
        var avatarQuery = input.AvatarQuery?.Trim() ?? "";
        var authorQuery = input.AuthorQuery?.Trim() ?? "";
        if (!string.IsNullOrWhiteSpace(avatarQuery) || !string.IsNullOrWhiteSpace(authorQuery))
        {
            if (!string.IsNullOrWhiteSpace(authorQuery))
            {
                var authorIndex = database.AuthorIds[index];
                if (matchingAuthorIndexes is null || !matchingAuthorIndexes.Contains(authorIndex)) return false;
            }

            var avatarName = string.IsNullOrWhiteSpace(avatarQuery) ? "" : PasAvatarName(database, index);
            var description = input.SearchDescription && !string.IsNullOrWhiteSpace(avatarQuery) ? PasDescription(database, index) : "";
            var tags = input.SearchTags && !string.IsNullOrWhiteSpace(avatarQuery) ? PasTagText(database, index) : "";
            var avatarMatches = string.IsNullOrWhiteSpace(avatarQuery)
                || (input.SearchAvatar && TextMatches(avatarQuery, input.SearchMode, avatarName, DecodePasAvatarId(database, index)))
                || (input.SearchDescription && TextMatches(avatarQuery, input.SearchMode, description))
                || (input.SearchTags && TextMatches(avatarQuery, input.SearchMode, tags));
            return avatarMatches && MatchesPlatformFilters(database.PlatformLabel, input);
        }

        var query = input.Query?.Trim() ?? "";
        var textMatches = query.Length == 0;
        var name = PasAvatarName(database, index);
        if (input.SearchAvatar)
        {
            if (TextMatches(query, input.SearchMode, name, DecodePasAvatarId(database, index))) textMatches = true;
        }

        if (input.SearchAuthor)
        {
            var authorIndex = database.AuthorIds[index];
            if (authorIndex < (uint)database.AuthorNames.Length && AuthorNameMatches(query, ReverseText(database.AuthorNames[(int)authorIndex]), input)) textMatches = true;
        }

        if (input.SearchDescription && TextMatches(query, input.SearchMode, PasDescription(database, index))) textMatches = true;
        if (input.SearchTags && TextMatches(query, input.SearchMode, PasTagText(database, index))) textMatches = true;
        if (!textMatches) return false;
        return MatchesPlatformFilters(database.PlatformLabel, input);
    }

    private static AvatarInput ReadPasAvatar(PasDatabaseData database, int index)
    {
        var id = DecodePasAvatarId(database, index);
        var authorName = PasAuthorName(database, index);
        var name = PasAvatarName(database, index);
        var description = PasDescription(database, index);
        var tags = PasTags(database, index);
        var raw = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["name"] = name,
            ["authorName"] = authorName,
            ["description"] = description,
            ["tags"] = tags,
            ["platform"] = database.PlatformLabel,
            ["pasFileDate"] = database.FileDate,
            ["pasIndex"] = index
        };

        return new AvatarInput
        {
            AvatarId = id,
            Name = string.IsNullOrWhiteSpace(name) ? id : name,
            AuthorName = authorName,
            Description = description,
            ReleaseStatus = "public",
            Platforms = database.PlatformLabel,
            Tags = tags,
            SourceUrl = $"https://vrchat.com/home/avatar/{id}",
            Notes = $"Found in Prismic AvatarSearch PAS database ({database.PlatformLabel}, {database.FileDate}).",
            RawJson = JsonSerializer.Serialize(raw, ProgramJson.Options),
            Source = "pas",
            RemoteUpdatedAt = database.FileDate
        };
    }

    private static string PasAuthorName(PasDatabaseData database, int index)
    {
        var authorIndex = database.AuthorIds[index];
        return authorIndex < (uint)database.AuthorNames.Length ? ReverseText(database.AuthorNames[(int)authorIndex]) : "";
    }

    private static string PasAvatarName(PasDatabaseData database, int index) =>
        index < database.AvatarNames.Length ? ReverseText(database.AvatarNames[index]) : "";

    private static string PasDescription(PasDatabaseData database, int index) =>
        index < database.AvatarDescriptions.Length ? ReverseText(database.AvatarDescriptions[index]) : "";

    private static string PasTagText(PasDatabaseData database, int index) =>
        index < database.AvatarTags.Length ? ReverseText(database.AvatarTags[index]) : "";

    private static PasUpdateStatus BuildPasUpdateStatus(PasDatabaseInfo? local, PasDatabaseInfo? remote, bool hasUpdate, string message = "")
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            if (local is null) message = "Prismic PAS is not cached yet.";
            else if (hasUpdate) message = $"Prismic PAS update available ({PasInfoLabel(local, "local cache")} -> {PasInfoLabel(remote, "remote database")}).";
            else message = "Prismic PAS is up to date.";
        }

        return new PasUpdateStatus(
            local is not null,
            hasUpdate,
            local?.FileDate ?? "",
            remote?.FileDate ?? "",
            local?.ContentLength ?? 0,
            remote?.ContentLength ?? 0,
            remote?.Location ?? PasDatabasePrimaryUrl,
            message);
    }

    private static string PasInfoLabel(PasDatabaseInfo? info, string fallback)
    {
        if (info is null) return fallback;
        if (!string.IsNullOrWhiteSpace(info.FileDate)) return info.FileDate;
        return info.ContentLength > 0 ? $"{info.ContentLength:n0} bytes" : fallback;
    }

    private static bool PasHasRemoteUpdate(PasDatabaseInfo? local, PasDatabaseInfo remote)
    {
        if (local is null) return true;
        if (!string.IsNullOrWhiteSpace(local.FileDate) && !string.IsNullOrWhiteSpace(remote.FileDate))
        {
            var dateComparison = string.Compare(remote.FileDate, local.FileDate, StringComparison.Ordinal);
            if (dateComparison > 0) return true;
            if (dateComparison < 0) return false;
        }

        if (remote.ContentLength > 0 && local.ContentLength > 0 && remote.ContentLength != local.ContentLength) return true;
        if (remote.LastModifiedUtc is { } remoteModified && local.LastModifiedUtc is { } localModified)
        {
            return remoteModified.UtcDateTime > localModified.UtcDateTime.AddMinutes(1);
        }

        return false;
    }

    private static async Task<PasDatabaseInfo> GetRemotePasDatabaseInfoAsync()
    {
        Exception? lastError = null;
        foreach (var url in new[] { PasDatabasePrimaryUrl, PasDatabaseBackupUrl })
        {
            try
            {
                return await GetRemotePasDatabaseInfoAsync(url);
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        throw new InvalidOperationException(lastError?.Message ?? "No Prismic PAS endpoint responded.");
    }

    private static async Task<PasDatabaseInfo> GetRemotePasDatabaseInfoAsync(string url)
    {
        long metadataLength = 0;
        DateTimeOffset? metadataModified = null;
        var metadataETag = "";

        try
        {
            using var headRequest = new HttpRequestMessage(HttpMethod.Head, url);
            using var headResponse = await PasHttp.SendAsync(headRequest, HttpCompletionOption.ResponseHeadersRead);
            if (headResponse.IsSuccessStatusCode)
            {
                metadataLength = headResponse.Content.Headers.ContentLength ?? 0;
                metadataModified = headResponse.Content.Headers.LastModified;
                metadataETag = headResponse.Headers.ETag?.Tag ?? "";
            }
        }
        catch
        {
            metadataLength = 0;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(0, 35);
        using var response = await PasHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"HTTP {(int)response.StatusCode} from {url}");

        var contentLength = response.Content.Headers.ContentLength;
        var totalLength = response.Content.Headers.ContentRange?.Length ?? (response.StatusCode == HttpStatusCode.PartialContent ? 0 : contentLength) ?? metadataLength;
        var modified = response.Content.Headers.LastModified ?? metadataModified;
        var etag = response.Headers.ETag?.Tag ?? metadataETag;
        if (response.StatusCode == HttpStatusCode.PartialContent || (contentLength is > 0 and <= 4096))
        {
            var bytes = await response.Content.ReadAsByteArrayAsync();
            if (bytes.Length >= 36) return ReadPasDatabaseInfo(bytes, url, totalLength > 0 ? totalLength : bytes.Length, modified, etag, true);
        }

        if (totalLength > 0) return new PasDatabaseInfo(url, "", totalLength, modified, etag, 0, 0, 0, 0, false);
        throw new InvalidOperationException($"Could not read the Prismic PAS header from {url}.");
    }

    private static PasDatabaseInfo? TryReadPasDatabaseInfo(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = File.OpenRead(path);
            if (stream.Length < 36) return null;
            var header = new byte[36];
            stream.ReadExactly(header);
            return ReadPasDatabaseInfo(header, path, stream.Length, new DateTimeOffset(File.GetLastWriteTimeUtc(path)), "", true);
        }
        catch
        {
            return null;
        }
    }

    private static PasDatabaseInfo ReadPasDatabaseInfo(byte[] bytes, string location, long contentLength, DateTimeOffset? lastModifiedUtc, string etag, bool headerVerified)
    {
        if (bytes.Length < 36 || Encoding.UTF8.GetString(bytes, 0, 3) != "PAS") throw new InvalidOperationException("response was not a PAS database");
        return new PasDatabaseInfo(
            location,
            ReadPasDate(bytes, 11),
            contentLength,
            lastModifiedUtc,
            etag,
            ReadUInt24BigEndian(bytes, 5),
            ReadUInt24BigEndian(bytes, 8),
            ReadUInt24BigEndian(bytes, 13),
            ReadUInt24BigEndian(bytes, 16),
            headerVerified);
    }

    private static void ClearAvatarDatabaseSearchCaches()
    {
        Cache.Clear();
        CountCache.Clear();
        lock (AllAvatarCountCacheGate) AllAvatarCountCache.Clear();
        lock (AllAvatarSearchSessionsGate) AllAvatarSearchSessions.Clear();
        lock (RemoteAvatarSearchSessionsGate) RemoteAvatarSearchSessions.Clear();
        lock (PasAuthorMatchCacheGate)
        {
            PasAuthorMatchCacheKey = "";
            PasAuthorMatchCache = new HashSet<uint>();
        }
    }

    private static async Task<PasDatabaseData> LoadPasDatabaseAsync(CancellationToken cancellationToken = default)
    {
        if (PasCache is not null) return PasCache;
        var path = PasDatabasePath();
        Directory.CreateDirectory(AppPaths.DatabaseDirectory);
        if (!File.Exists(path) || new FileInfo(path).Length == 0)
        {
            await DownloadPasDatabaseAsync(path, cancellationToken);
        }

        try
        {
            PasCache = ParsePasDatabase(await File.ReadAllBytesAsync(path, cancellationToken), path, cancellationToken);
            return PasCache;
        }
        catch
        {
            cancellationToken.ThrowIfCancellationRequested();
            await DownloadPasDatabaseAsync(path, cancellationToken);
            PasCache = ParsePasDatabase(await File.ReadAllBytesAsync(path, cancellationToken), path, cancellationToken);
            return PasCache;
        }
    }

    private static async Task DownloadPasDatabaseAsync(string path, CancellationToken cancellationToken = default)
    {
        Exception? lastError = null;
        foreach (var url in new[] { PasDatabasePrimaryUrl, PasDatabaseBackupUrl })
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var response = await PasHttp.GetAsync(url, cancellationToken);
                var lastModified = response.Content.Headers.LastModified;
                var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"HTTP {(int)response.StatusCode}");
                if (bytes.Length < 36 || Encoding.UTF8.GetString(bytes, 0, 3) != "PAS") throw new InvalidOperationException("response was not a PAS database");
                var temp = path + ".download";
                await File.WriteAllBytesAsync(temp, bytes, cancellationToken);
                File.Move(temp, path, true);
                if (lastModified is not null) File.SetLastWriteTimeUtc(path, lastModified.Value.UtcDateTime);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        throw new InvalidOperationException($"Could not download the Prismic PAS database. Last error: {lastError?.Message ?? "unknown error"}");
    }

    private static PasDatabaseData ParsePasDatabase(byte[] bytes, string path, CancellationToken cancellationToken = default)
    {
        if (bytes.Length < 36 || Encoding.UTF8.GetString(bytes, 0, 3) != "PAS") throw new InvalidOperationException("The Prismic PAS database file is invalid.");
        var version = (bytes[3] >> 5) & 31;
        var platform = bytes[3] & 7;
        var offset = 5;
        var avatarCount = ReadUInt24BigEndian(bytes, offset);
        offset += 3;
        var authorCount = ReadUInt24BigEndian(bytes, offset);
        offset += 3;
        var fileDate = ReadPasDate(bytes, offset);
        offset += 2;
        var fileAvatars = ReadUInt24BigEndian(bytes, offset);
        offset += 3;
        var fileAuthors = ReadUInt24BigEndian(bytes, offset);
        offset += 3;
        var flagSize = bytes[offset++];
        var randomBytes = bytes.Skip(offset).Take(16).ToArray();
        offset += 16;
        var dynamicBytes = BuildPasDynamicBytes(version, flagSize, randomBytes);

        var avatarIdLength = checked(fileAvatars * 16);
        var avatarIds = new byte[avatarIdLength];
        Buffer.BlockCopy(bytes, offset, avatarIds, 0, avatarIdLength);
        offset += avatarIdLength;
        offset += checked(fileAvatars * flagSize);

        var authorIds = new uint[fileAvatars];
        var authorIndexMask = PasAuthorIndexMask(fileAuthors);
        for (var i = 0; i < authorIds.Length; i++)
        {
            authorIds[i] = BitConverter.ToUInt32(bytes, offset + (i * 4)) & authorIndexMask;
        }
        offset += checked(fileAvatars * 4);

        var text = Encoding.UTF8.GetString(bytes, offset, bytes.Length - offset);
        var textSections = text.Split('\n', 2);
        if (textSections.Length < 2) throw new InvalidOperationException("The Prismic PAS database text section is invalid.");
        var authorNames = textSections[0].Split('\r');
        var avatarRows = textSections[1].Split('\r');
        if (avatarRows.Length < fileAvatars || authorNames.Length < fileAuthors) throw new InvalidOperationException("The Prismic PAS database row counts do not match the header.");

        // Each PAS avatar row stores the name, description, and tags as
        // individually reversed tab-separated fields. Keep the fields split so
        // description/tag searches do not need an API request for every result.
        var avatarNames = new string[fileAvatars];
        var avatarDescriptions = new string[fileAvatars];
        var avatarTags = new string[fileAvatars];
        for (var i = 0; i < fileAvatars; i++)
        {
            if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            var fields = avatarRows[i].Split('\t', 3, StringSplitOptions.None);
            avatarNames[i] = fields.Length > 0 ? fields[0] : "";
            avatarDescriptions[i] = fields.Length > 1 ? fields[1] : "";
            avatarTags[i] = fields.Length > 2 ? fields[2] : "";
        }

        return new PasDatabaseData(path, PlatformLabelFromPas(platform), fileDate, avatarCount, authorCount, fileAvatars, fileAuthors, dynamicBytes, avatarIds, authorIds, avatarNames, authorNames, avatarDescriptions, avatarTags);
    }

    private static uint PasAuthorIndexMask(int fileAuthorCount)
    {
        var maxIndex = (uint)Math.Max(0, fileAuthorCount - 1);
        uint mask = 0;
        while (mask < maxIndex) mask = (mask << 1) | 1;
        return mask;
    }

    private static byte[] BuildPasDynamicBytes(int version, int flagSize, byte[] randomBytes)
    {
        byte[] staticBytes = [208, 29, 107, 36, 251, 69, 122, 14, 67, 204, 171, 246, 106, 38, 183, 224];
        var dynamicBytes = new byte[16];
        for (var i = 0; i < dynamicBytes.Length; i++)
        {
            dynamicBytes[i] = version == 0
                ? (byte)(staticBytes[i] ^ randomBytes[i])
                : (byte)(((byte)(staticBytes[(i + version) % 16] + flagSize)) ^ randomBytes[i]);
        }
        return dynamicBytes;
    }

    private static string DecodePasAvatarId(PasDatabaseData database, int index)
    {
        Span<byte> data = stackalloc byte[16];
        database.AvatarIds.AsSpan(index * 16, 16).CopyTo(data);
        for (var i = data.Length - 1; i >= 0; i--)
        {
            var previousIndex = (i + data.Length - 1) % data.Length;
            data[i] = (byte)(data[i] ^ data[previousIndex] ^ database.DynamicBytes[i]);
        }

        Span<char> reversedHex = stackalloc char[32];
        var p = reversedHex.Length - 1;
        for (var i = 0; i < data.Length; i++)
        {
            reversedHex[p--] = HexChar(data[i] >> 4);
            reversedHex[p--] = HexChar(data[i] & 15);
        }

        var raw = new string(reversedHex);
        return $"avtr_{raw[..8]}-{raw[8..12]}-{raw[12..16]}-{raw[16..20]}-{raw[20..]}";
    }

    private static char HexChar(int value) => (char)(value < 10 ? '0' + value : 'a' + value - 10);
    private static int ReadUInt24BigEndian(byte[] bytes, int offset) => (bytes[offset] << 16) | (bytes[offset + 1] << 8) | bytes[offset + 2];
    private static string ReadPasDate(byte[] bytes, int offset)
    {
        var packed = ((bytes[offset] << 8) | bytes[offset + 1]) >> 3;
        return $"20{((packed >> 9) + 16):00}-{((packed >> 5) & 15):00}-{(packed & 31):00}";
    }
    private static string ReverseText(string value)
    {
        var chars = value.ToCharArray();
        Array.Reverse(chars);
        return new string(chars);
    }
    private static string PlatformLabelFromPas(int platform) => platform switch
    {
        2 => "Android",
        4 => "iOS",
        7 => "PC",
        _ => $"PAS {platform}"
    };
    private static string PasTags(PasDatabaseData database, int index) =>
        MergeTagText(PasTagText(database, index), $"prismic pas, avatarsearch, {database.PlatformLabel}");
    private static string PasDatabasePath() => Path.Combine(AppPaths.DatabaseDirectory, PasDatabaseFileName);
    private static string PasCacheKey(AvatarSearchInput input, int page, int limit)
    {
        var path = PasDatabasePath();
        var stamp = File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : 0;
        return $"pas\n{path}\n{stamp}\n{input.Query?.Trim() ?? ""}\n{input.AvatarQuery?.Trim() ?? ""}\n{input.AuthorQuery?.Trim() ?? ""}\n{input.AuthorId?.Trim() ?? ""}\n{input.ExactAuthorName}\n{input.SearchAvatar}\n{input.SearchAuthor}\n{input.SearchDescription}\n{input.SearchTags}\n{input.SearchMode}\n{input.PlatformFilters}\n{input.Sort}\n{page}\n{limit}";
    }

    private static void Shuffle<T>(IList<T> items)
    {
        for (var i = items.Count - 1; i > 0; i--)
        {
            var j = Random.Shared.Next(i + 1);
            (items[i], items[j]) = (items[j], items[i]);
        }
    }

    private static void AddDedupedAvatarResults(IEnumerable<AvatarDatabaseSearchResult> providerPages, List<AvatarInput> unique, Dictionary<string, AvatarInput> byDuplicateKey)
    {
        var pages = providerPages.ToList();
        if (pages.Count == 0) return;
        var maxResults = pages.Max(x => x.Results.Count);
        for (var index = 0; index < maxResults; index++)
        {
            foreach (var page in pages)
            {
                if (index >= page.Results.Count) continue;
                AddDedupedAvatar(page.Results[index], unique, byDuplicateKey);
            }
        }
    }

    private static void AddDedupedAvatar(AvatarInput avatar, List<AvatarInput> unique, Dictionary<string, AvatarInput> byDuplicateKey)
    {
        var keys = AvatarDuplicateKeys(avatar).ToList();
        var existing = keys
            .Select(key => byDuplicateKey.TryGetValue(key, out var found) ? found : null)
            .FirstOrDefault(found => found is not null);
        if (existing is not null)
        {
            // Only merge provider source badges when the providers agree on the
            // same avatar ID. Name/image fallback keys still dedupe the card,
            // but they must not claim database membership for a different ID.
            AddHiddenDuplicateBadges(existing, avatar, HasSameAvatarId(existing, avatar));
            return;
        }

        foreach (var key in keys) byDuplicateKey.TryAdd(key, avatar);
        unique.Add(avatar);
    }

    private static bool BooleanIdentity(bool value) => value;

    private static IEnumerable<string> AvatarDuplicateKeys(AvatarInput avatar)
    {
        var id = string.IsNullOrWhiteSpace(avatar.AvatarId) ? avatar.Id : avatar.AvatarId;
        // A real VRChat avatar ID is the authoritative identity. Do not also
        // emit visual/name fallbacks for identified records: two different
        // avatars can legitimately share a name, author, or thumbnail, and
        // those fallback keys would collapse valid search results.
        if (!string.IsNullOrWhiteSpace(id))
        {
            yield return "id:" + id.Trim();
            yield break;
        }

        var name = NormalizeDuplicateText(avatar.Name);
        var image = NormalizeDuplicateImageUrl(string.IsNullOrWhiteSpace(avatar.ThumbnailImageUrl) ? avatar.ImageUrl : avatar.ThumbnailImageUrl);
        if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(image))
        {
            var author = NormalizeDuplicateText(avatar.AuthorName);
            yield return $"visual:{name}|{author}|{image}";
            yield return $"visual-name:{name}|{image}";
        }

        var authorName = NormalizeDuplicateText(avatar.AuthorName);
        if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(authorName))
        {
            yield return $"name-author:{name}|{authorName}";
        }
    }

    private static string NormalizeDuplicateText(string? value) =>
        string.Concat((value ?? "").Where(char.IsLetterOrDigit)).Trim().ToLowerInvariant();

    private static string NormalizeDuplicateImageUrl(string? value)
    {
        var text = (value ?? "").Trim();
        if (string.IsNullOrWhiteSpace(text)) return "";
        var queryIndex = text.IndexOf('?', StringComparison.Ordinal);
        if (queryIndex >= 0) text = text[..queryIndex];
        return text.TrimEnd('/').ToLowerInvariant();
    }

    private static bool HasSameAvatarId(AvatarInput first, AvatarInput second)
    {
        var firstId = string.IsNullOrWhiteSpace(first.AvatarId) ? first.Id : first.AvatarId;
        var secondId = string.IsNullOrWhiteSpace(second.AvatarId) ? second.Id : second.AvatarId;
        return !string.IsNullOrWhiteSpace(firstId)
            && !string.IsNullOrWhiteSpace(secondId)
            && string.Equals(firstId.Trim(), secondId.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static void AddHiddenDuplicateBadges(AvatarInput target, AvatarInput hidden, bool mergeSource)
    {
        if (mergeSource) target.Source = MergeSourceTags(target.Source, hidden.Source);
        target.Platforms = MergeTagText(target.Platforms, hidden.Platforms);
        target.Tags = MergeTagText(target.Tags, hidden.Tags);
        if (string.IsNullOrWhiteSpace(target.Name)) target.Name = hidden.Name;
        if (string.IsNullOrWhiteSpace(target.AuthorId)) target.AuthorId = hidden.AuthorId;
        if (string.IsNullOrWhiteSpace(target.AuthorName)) target.AuthorName = hidden.AuthorName;
        if (string.IsNullOrWhiteSpace(target.Description)) target.Description = hidden.Description;
        if (string.IsNullOrWhiteSpace(target.ImageUrl)) target.ImageUrl = hidden.ImageUrl;
        if (string.IsNullOrWhiteSpace(target.ThumbnailImageUrl)) target.ThumbnailImageUrl = string.IsNullOrWhiteSpace(hidden.ThumbnailImageUrl) ? hidden.ImageUrl : hidden.ThumbnailImageUrl;
        target.ReleaseStatus = PreferredReleaseStatus(target.ReleaseStatus, hidden.ReleaseStatus);
        if (string.IsNullOrWhiteSpace(target.Version)) target.Version = hidden.Version;
        if (string.IsNullOrWhiteSpace(target.SourceUrl)) target.SourceUrl = hidden.SourceUrl;
        if (string.IsNullOrWhiteSpace(target.RawJson)) target.RawJson = hidden.RawJson;
    }

    private static string PreferredReleaseStatus(string? current, string? incoming)
    {
        var currentValue = current?.Trim() ?? "";
        var incomingValue = incoming?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(incomingValue)) return currentValue;
        if (IsUnavailableDatabaseReleaseStatus(incomingValue) && !IsUnavailableDatabaseReleaseStatus(currentValue)) return incomingValue;
        if (string.IsNullOrWhiteSpace(currentValue)) return incomingValue;
        if (currentValue.Equals("public", StringComparison.OrdinalIgnoreCase) && !incomingValue.Equals("public", StringComparison.OrdinalIgnoreCase)) return incomingValue;
        return currentValue;
    }

    private static bool IsUnavailableDatabaseReleaseStatus(string? status)
    {
        var value = status?.Trim() ?? "";
        return value.Equals("hidden", StringComparison.OrdinalIgnoreCase)
            || value.Equals("private", StringComparison.OrdinalIgnoreCase)
            || value.Equals("deleted", StringComparison.OrdinalIgnoreCase)
            || value.Equals("unavailable", StringComparison.OrdinalIgnoreCase);
    }

    private static HashSet<string> RandomExcludedAvatarIds(AvatarSearchInput input) =>
        (input.ExcludedAvatarIds ?? [])
            .Select(id => id?.Trim() ?? "")
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static bool IsRandomDatabaseAvatarEligible(AvatarInput avatar, ISet<string>? excludedAvatarIds = null)
    {
        var id = string.IsNullOrWhiteSpace(avatar.AvatarId) ? avatar.Id : avatar.AvatarId;
        return !string.IsNullOrWhiteSpace(id)
            && !IsUnavailableDatabaseReleaseStatus(avatar.ReleaseStatus)
            && (excludedAvatarIds is null || !excludedAvatarIds.Contains(id));
    }

    private static string MergeSourceTags(params string[] sources) =>
        string.Join(", ", sources
            .SelectMany(x => (x ?? "").Split(new[] { ',', '+', '|', ';' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase));

    private static string MergeTagText(params string[] tagSets) =>
        string.Join(", ", tagSets
            .SelectMany(x => (x ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase));

    private static async Task<AvatarDatabaseSearchResult> SearchAvtrZipAsync(AvatarSearchInput input, VrChatClient? vrchat, bool fillPage = true, CancellationToken cancellationToken = default)
    {
        var query = input.Query?.Trim() ?? "";
        if (query.Length > 0 && query.Length < 3 && !IsAuthorNameOnlySearch(input) && !HasOptionFilter(input))
            throw new InvalidOperationException("Enter at least 3 characters to search AVTR.zip.");
        if (!HasSearchField(input)) throw new InvalidOperationException("Enable at least one search field.");

        var page = Math.Max(1, input.Page);
        var limit = Math.Clamp(input.Limit <= 0 ? 50 : input.Limit, 1, 50);
        var cacheKey = AvtrZipCacheKey(input, page, limit) + (fillPage ? "\nfilled" : "\nsource");
        if (Cache.TryGetValue(cacheKey, out var cached) && DateTimeOffset.UtcNow - cached.CachedAt < TimeSpan.FromMinutes(3))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (vrchat is not null) await HydrateVrChatResultsAsync(cached.Results, vrchat, cancellationToken);
            return cached with { CachedAt = DateTimeOffset.UtcNow };
        }

        await QueryGate.WaitAsync(cancellationToken);
        try
        {
            // AVTR.zip page numbers are gateway transport, not VRCNeph's result pages.
            // Keep requesting transport pages until the local page is full after
            // matching and deduplication. A later gateway failure must not discard
            // the valid results already collected.
            var gatewayPage = await QueryAvtrZipAvatarsAsync(query, page, cancellationToken);
            var unique = new List<AvatarInput>();
            var byDuplicateKey = new Dictionary<string, AvatarInput>(StringComparer.OrdinalIgnoreCase);
            AddDedupedAvatarResults([gatewayPage.Result with { Results = gatewayPage.Result.Results.Where(x => AvatarMatchesSearch(x, input)).ToList() }], unique, byDuplicateKey);
            var gatewayHasMore = gatewayPage.Result.HasMore;
            var nextGatewayPage = page + 1;
            while (fillPage && unique.Count < limit && gatewayHasMore)
            {
                try
                {
                    var followUp = await QueryAvtrZipAvatarsAsync(query, nextGatewayPage++, cancellationToken);
                    AddDedupedAvatarResults([followUp.Result with { Results = followUp.Result.Results.Where(x => AvatarMatchesSearch(x, input)).ToList() }], unique, byDuplicateKey);
                    gatewayHasMore = followUp.Result.HasMore;
                    if (followUp.Result.Results.Count == 0) break;
                }
                catch
                {
                    // The collected results are still a usable answer. The gateway can
                    // reject later transport pages even while the first page succeeds.
                    break;
                }
            }

            var results = unique.Take(limit).ToList();
            cancellationToken.ThrowIfCancellationRequested();
            if (vrchat is not null) await HydrateVrChatResultsAsync(results, vrchat, cancellationToken);
            var result = gatewayPage.Result with { Results = results, Page = page, HasMore = gatewayHasMore || unique.Count > limit };
            Cache[cacheKey] = result;
            return result;
        }
        finally
        {
            QueryGate.Release();
        }
    }

    private static async Task<AvatarDatabaseCountResult> CountAvtrZipAsync(AvatarSearchInput input, CancellationToken cancellationToken = default)
    {
        var query = input.Query?.Trim() ?? "";
        if (query.Length > 0 && query.Length < 3 && !IsAuthorNameOnlySearch(input) && !HasOptionFilter(input))
            throw new InvalidOperationException("Enter at least 3 characters to search AVTR.zip.");
        if (!HasSearchField(input)) throw new InvalidOperationException("Enable at least one search field.");

        var countKey = AvtrZipCacheKey(input, 1, 50);
        if (CountCache.TryGetValue(countKey, out var cached) && DateTimeOffset.UtcNow - cached.CachedAt < TimeSpan.FromMinutes(3)) return cached;

        await QueryGate.WaitAsync(cancellationToken);
        try
        {
            int total;
            if (!string.IsNullOrWhiteSpace(input.AvatarQuery) && !string.IsNullOrWhiteSpace(input.AuthorQuery))
            {
                var matchingIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (var page = 1; ; page++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var gatewayPage = await QueryAvtrZipAvatarsAsync(query, page, cancellationToken);
                    foreach (var avatar in gatewayPage.Result.Results)
                    {
                        if (!AvatarMatchesSearch(avatar, input)) continue;
                        var id = string.IsNullOrWhiteSpace(avatar.AvatarId) ? avatar.Id : avatar.AvatarId;
                        if (!string.IsNullOrWhiteSpace(id)) matchingIds.Add(id.Trim());
                    }
                    if (!gatewayPage.Result.HasMore || gatewayPage.Result.Results.Count == 0) break;
                }
                total = matchingIds.Count;
            }
            else
            {
                var gatewayPage = await QueryAvtrZipAvatarsAsync(query, 1, cancellationToken);
                total = gatewayPage.TotalCount;
            }

            var count = new AvatarDatabaseCountResult(query, total, DateTimeOffset.UtcNow);
            CountCache[countKey] = count;
            return count;
        }
        finally
        {
            QueryGate.Release();
        }
    }

    private static async Task<AvatarDatabaseSearchResult> RandomAvtrZipAsync(AvatarSearchInput input, VrChatClient? vrchat, CancellationToken cancellationToken = default)
    {
        var limit = Math.Clamp(input.Limit <= 0 ? 50 : input.Limit, 1, 50);
        var excludedAvatarIds = RandomExcludedAvatarIds(input);
        var results = new List<AvatarInput>();
        var byDuplicateKey = new Dictionary<string, AvatarInput>(StringComparer.OrdinalIgnoreCase);
        var total = 0;

        // The gateway asks AVTR.zip for its seeded whole-catalogue random ordering.
        // A fresh server-generated seed is used on every request. Additional bounded
        // batches are only needed when exclusions or malformed records leave a gap.
        for (var attempt = 0; results.Count < limit && attempt < 6; attempt++)
        {
            var requested = Math.Clamp(limit - results.Count, 1, 50);
            var batch = await QueryAvtrZipRandomAsync(requested, cancellationToken);
            total = batch.TotalCount;
            foreach (var avatar in batch.Results)
            {
                if (!IsRandomDatabaseAvatarEligible(avatar, excludedAvatarIds)) continue;
                AddDedupedAvatar(avatar, results, byDuplicateKey);
                if (results.Count >= limit) break;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (vrchat is not null) await HydrateVrChatResultsAsync(results, vrchat, cancellationToken);
        var finalResults = results.Where(avatar => IsRandomDatabaseAvatarEligible(avatar, excludedAvatarIds)).Take(limit).ToList();
        if (finalResults.Count < limit)
            throw new InvalidOperationException($"AVTR.zip could not return {limit} distinct random avatars.");
        return new AvatarDatabaseSearchResult(finalResults, 1, false, DateTimeOffset.UtcNow, total);
    }

    private static async Task<AvtrZipRandomBatch> QueryAvtrZipRandomAsync(int limit, CancellationToken cancellationToken = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 50);
        var body = await GetAvtrZipGatewayStringAsync($"random?limit={safeLimit}", cancellationToken);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (!root.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True
            || !root.TryGetProperty("provider", out var provider) || provider.ValueKind != JsonValueKind.String
            || !string.Equals(provider.GetString(), "avtrzip", StringComparison.OrdinalIgnoreCase)
            || !root.TryGetProperty("seed", out var seedElement) || seedElement.ValueKind != JsonValueKind.Number
            || !seedElement.TryGetUInt32(out var seed)
            || !root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("AVTR.zip random gateway returned an unexpected response.");

        var totalCount = ReadInt(root, "total", -1);
        if (totalCount <= 0)
            throw new InvalidOperationException("AVTR.zip random gateway did not report a valid catalogue total.");

        var results = new List<AvatarInput>();
        foreach (var item in items.EnumerateArray())
        {
            var avatar = ReadAvtrZipAvatar(item);
            if (!string.IsNullOrWhiteSpace(avatar.AvatarId)) results.Add(avatar);
        }
        if (results.Count > safeLimit)
            throw new InvalidOperationException("AVTR.zip random gateway returned more avatars than requested.");

        return new AvtrZipRandomBatch(results, totalCount, seed);
    }

    private static async Task<AvtrZipSearchPage> QueryAvtrZipAvatarsAsync(string query, int page, CancellationToken cancellationToken = default)
    {
        var safePage = Math.Max(1, page);
        var url = $"search?q={Uri.EscapeDataString(query)}&page={safePage}&limit=50";
        var body = await GetAvtrZipGatewayStringAsync(url, cancellationToken);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (!root.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
            throw new InvalidOperationException("AVTR.zip gateway returned an unexpected response.");

        var results = new List<AvatarInput>();
        if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                var avatar = ReadAvtrZipAvatar(item);
                if (!string.IsNullOrWhiteSpace(avatar.AvatarId)) results.Add(avatar);
            }
        }

        var totalCount = ReadInt(root, "total", results.Count);
        var hasMore = root.TryGetProperty("hasMore", out var more) && more.ValueKind == JsonValueKind.True;
        return new AvtrZipSearchPage(
            new AvatarDatabaseSearchResult(results, safePage, hasMore, DateTimeOffset.UtcNow, totalCount),
            totalCount);
    }

    private static AvatarInput ReadAvtrZipAvatar(JsonElement item)
    {
        var id = ReadString(item, "id");
        var name = ReadString(item, "name");
        var useCount = ReadInt(item, "useCount");
        return new AvatarInput
        {
            AvatarId = id,
            Name = string.IsNullOrWhiteSpace(name) ? id : name,
            AuthorName = ReadString(item, "authorName"),
            AuthorId = ReadString(item, "authorId"),
            ReleaseStatus = "public",
            Tags = ReadString(item, "tags"),
            SourceUrl = string.IsNullOrWhiteSpace(id) ? AvtrZipGatewayBaseUrl : $"https://vrchat.com/home/avatar/{id}",
            Notes = useCount > 0 ? $"Found through AVTR.zip. Used {useCount} times." : "Found through AVTR.zip.",
            RawJson = item.GetRawText(),
            Source = "avtrzip"
        };
    }

    private static async Task<string> GetAvtrZipGatewayStringAsync(string relativeUrl, CancellationToken cancellationToken = default)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, relativeUrl);
                var key = ReadAvatarGatewayKey();
                if (key.Length > 0) request.Headers.Add("X-Avatar-Key", key);
                using var response = await AvtrZipHttp.SendAsync(request, cancellationToken);
                var body = await response.Content.ReadAsStringAsync();
                if (response.IsSuccessStatusCode) return body;
                if (attempt < 3 && IsTransientAvtrZipGatewayStatus(response.StatusCode))
                {
                    await Task.Delay(AvtrZipRetryDelay(response, attempt), cancellationToken);
                    continue;
                }
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                    throw new InvalidOperationException(key.Length > 0
                        ? "The key in avatar-key.txt was not accepted by the AVTR.zip gateway."
                        : "The AVTR.zip gateway needs a key. Put it into avatar-key.txt in Documents\\VRCNeph.");
                throw new InvalidOperationException($"AVTR.zip gateway request failed ({(int)response.StatusCode}).");
            }
            catch (Exception ex) when (attempt < 3 && !cancellationToken.IsCancellationRequested && (ex is HttpRequestException or TaskCanceledException))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), cancellationToken);
            }
        }

        throw new InvalidOperationException("AVTR.zip gateway request could not be completed after retries.");
    }

    // The key belongs to the person, never to the source or a release. Read each time, so a new one counts at once.
    private static string ReadAvatarGatewayKey()
    {
        try
        {
            var file = new FileInfo(AppPaths.AvatarKeyPath);
            if (!file.Exists || file.Length > 512) return "";
            var key = File.ReadAllText(file.FullName).Trim();
            return key.Length is >= 16 and <= 128 && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? key : "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    private static bool IsTransientAvtrZipGatewayStatus(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
        || (int)statusCode == 500;

    private static TimeSpan AvtrZipRetryDelay(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter?.Delta;
        if (retryAfter is not null && retryAfter > TimeSpan.Zero)
            return retryAfter > TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : retryAfter.Value;
        return TimeSpan.FromMilliseconds(500 * attempt);
    }

    private static async Task HydrateVrChatResultsAsync(List<AvatarInput> avatars, VrChatClient vrchat, CancellationToken cancellationToken = default)
    {
        if (avatars.Count == 0) return;
        var session = await vrchat.GetSessionAsync();
        if (!session.IsLoggedIn) return;

        using var gate = new SemaphoreSlim(5, 5);
        var tasks = avatars
            .Where(NeedsVrChatAvatarHydration)
            .Select(async avatar =>
            {
                await gate.WaitAsync(cancellationToken);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var details = await FetchCachedVrChatAvatarAsync(vrchat, avatar.AvatarId);
                    if (details is not null) MergeVrChatDetailsIntoAvatar(avatar, details);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                }
                finally
                {
                    gate.Release();
                }
        });
        await Task.WhenAll(tasks);
    }

    private static bool NeedsVrChatAvatarHydration(AvatarInput avatar) =>
        !string.IsNullOrWhiteSpace(avatar.AvatarId)
        && (string.IsNullOrWhiteSpace(avatar.ThumbnailImageUrl)
            || string.IsNullOrWhiteSpace(avatar.ImageUrl)
            || string.IsNullOrWhiteSpace(avatar.AuthorName)
            || string.IsNullOrWhiteSpace(avatar.AuthorId)
            || string.IsNullOrWhiteSpace(avatar.ReleaseStatus)
            || avatar.ReleaseStatus.Trim().Equals("public", StringComparison.OrdinalIgnoreCase));

    private static async Task<AvatarInput?> FetchCachedVrChatAvatarAsync(VrChatClient vrchat, string avatarId)
    {
        lock (VrChatAvatarDetailCache)
        {
            if (VrChatAvatarDetailCache.TryGetValue(avatarId, out var cached)) return cached;
        }

        var details = await vrchat.FetchAvatarAsync(avatarId);
        lock (VrChatAvatarDetailCache) VrChatAvatarDetailCache[avatarId] = details;
        return details;
    }

    private static void MergeVrChatDetailsIntoAvatar(AvatarInput avatar, AvatarInput details)
    {
        if (!string.IsNullOrWhiteSpace(details.ImageUrl)) avatar.ImageUrl = details.ImageUrl;
        if (!string.IsNullOrWhiteSpace(details.ThumbnailImageUrl) || !string.IsNullOrWhiteSpace(details.ImageUrl)) avatar.ThumbnailImageUrl = string.IsNullOrWhiteSpace(details.ThumbnailImageUrl) ? details.ImageUrl : details.ThumbnailImageUrl;
        if (!string.IsNullOrWhiteSpace(details.AuthorId)) avatar.AuthorId = details.AuthorId;
        if (!string.IsNullOrWhiteSpace(details.Description)) avatar.Description = details.Description;
        if (!string.IsNullOrWhiteSpace(details.AuthorName)) avatar.AuthorName = details.AuthorName;
        if (!string.IsNullOrWhiteSpace(details.Name)) avatar.Name = details.Name;
        if (!string.IsNullOrWhiteSpace(details.Version)) avatar.Version = details.Version;
        if (!string.IsNullOrWhiteSpace(details.Platforms)) avatar.Platforms = details.Platforms;
        if (!string.IsNullOrWhiteSpace(details.RemoteCreatedAt)) avatar.RemoteCreatedAt = details.RemoteCreatedAt;
        if (!string.IsNullOrWhiteSpace(details.RemoteUpdatedAt)) avatar.RemoteUpdatedAt = details.RemoteUpdatedAt;
        avatar.ReleaseStatus = PreferredReleaseStatus(avatar.ReleaseStatus, details.ReleaseStatus);
        if (string.IsNullOrWhiteSpace(avatar.SourceUrl)) avatar.SourceUrl = details.SourceUrl;
        avatar.Tags = MergeTagText(avatar.Tags, details.Tags);
    }

    private static bool IsAllProvider(AvatarSearchInput input) => string.Equals(input.Provider, "all", StringComparison.OrdinalIgnoreCase);
    private static bool IsAvtrZipProvider(AvatarSearchInput input) => string.Equals(input.Provider, "avtrzip", StringComparison.OrdinalIgnoreCase);
    private static bool IsPasProvider(AvatarSearchInput input) => string.Equals(input.Provider, "pas", StringComparison.OrdinalIgnoreCase);
    private static AvatarSearchInput ProviderSearchInput(AvatarSearchInput input, string provider)
    {
        // Only VRCX exposes a trustworthy author-ID filter. The author card also
        // supplies the visible name, so PAS and AVTR.zip must use that name as a
        // normal author search instead of interpreting the ID as universal.
        // For a combined avatar-and-author search, use the author as each source's
        // broad query, then filter those candidates by avatar name locally.
        var sourceQuery = input.SearchAvatar && input.SearchAuthor
            && !string.IsNullOrWhiteSpace(input.AvatarQuery)
            && !string.IsNullOrWhiteSpace(input.AuthorQuery)
                ? input.AuthorQuery.Trim()
                : input.Query;
        return !string.IsNullOrWhiteSpace(input.AuthorId) && !provider.Equals("vrcx", StringComparison.OrdinalIgnoreCase)
            ? input with { Provider = provider, AuthorId = "", Query = sourceQuery }
            : input with { Provider = provider, Query = sourceQuery };
    }
    private static bool IsAuthorNameOnlySearch(AvatarSearchInput input) =>
        input.SearchAuthor && !input.SearchAvatar && !input.SearchDescription && !input.SearchTags && !HasOptionFilter(input)
        && (!string.IsNullOrWhiteSpace(input.AuthorQuery) || !string.IsNullOrWhiteSpace(input.Query));
    private static string AvtrZipCacheKey(AvatarSearchInput input, int page, int limit) =>
        $"avtrzip\n{input.Query?.Trim() ?? ""}\n{input.AvatarQuery?.Trim() ?? ""}\n{input.AuthorQuery?.Trim() ?? ""}\n{input.AuthorId?.Trim() ?? ""}\n{input.ExactAuthorName}\n{input.SearchAvatar}\n{input.SearchAuthor}\n{input.SearchDescription}\n{input.SearchTags}\n{input.SearchMode}\n{input.PlatformFilters}\n{input.Sort}\n{page}\n{limit}";
    private static string AllSearchCacheKey(AvatarSearchInput input, int limit) =>
        $"all-avatar-search\n{input.Query?.Trim() ?? ""}\n{input.AvatarQuery?.Trim() ?? ""}\n{input.AuthorQuery?.Trim() ?? ""}\n{input.AuthorId?.Trim() ?? ""}\n{input.ExactAuthorName}\n{input.SearchAvatar}\n{input.SearchAuthor}\n{input.SearchDescription}\n{input.SearchTags}\n{input.SearchMode}\n{input.PlatformFilters}\n{input.Sort}\n{limit}";
    private static async Task<AvatarDatabaseSearchResult> SearchRemoteVrcxAsync(AvatarSearchInput input, VrChatClient? vrchat, bool fillPage = true, CancellationToken cancellationToken = default)
    {
        var query = input.Query?.Trim() ?? "";
        if (query.Length > 0 && query.Length < 3 && !IsAuthorIdOnlySearch(input) && !HasOptionFilter(input)) throw new InvalidOperationException("Enter at least 3 characters to search the VRCX-compatible remote database.");
        if (!HasSearchField(input)) throw new InvalidOperationException("Enable at least one search field.");
        var page = Math.Max(1, input.Page);
        var limit = Math.Clamp(input.Limit <= 0 ? 50 : input.Limit, 1, 50);
        var cacheKey = RemoteVrcxCacheKey(input, page, limit) + (fillPage ? "\nfilled-page" : "\nsource-page");
        if (Cache.TryGetValue(cacheKey, out var cached) && DateTimeOffset.UtcNow - cached.CachedAt < TimeSpan.FromMinutes(3))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (vrchat is not null) await HydrateVrChatResultsAsync(cached.Results, vrchat, cancellationToken);
            return cached with { CachedAt = DateTimeOffset.UtcNow };
        }

        if (!fillPage)
        {
            var sourceResults = await LoadRemoteVrcxAvatarsAsync(input, page, VrcxRemotePageSize, cancellationToken);
            var sourceHasMore = sourceResults.Count >= VrcxRemotePageSize;
            cancellationToken.ThrowIfCancellationRequested();
            if (vrchat is not null) await HydrateVrChatResultsAsync(sourceResults, vrchat, cancellationToken);
            sourceResults = sourceResults.Where(x => AvatarMatchesSearch(x, input)).Take(limit).ToList();
            var sourceResult = new AvatarDatabaseSearchResult(sourceResults, page, sourceHasMore, DateTimeOffset.UtcNow);
            Cache[cacheKey] = sourceResult;
            return sourceResult;
        }

        var session = GetRemoteAvatarSearchSession(input, limit);
        await session.Gate.WaitAsync(cancellationToken);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (now - session.LastUsedAt >= TimeSpan.FromMinutes(3)) session.Reset();
            session.LastUsedAt = now;
            var targetCount = checked(page * limit + 1);
            while (session.Results.Count < targetCount && session.HasMore)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sourcePage = session.NextSourcePage;
                var sourceResults = await LoadRemoteVrcxAvatarsAsync(input, sourcePage, VrcxRemotePageSize, cancellationToken);
                var sourceHasMore = sourceResults.Count >= VrcxRemotePageSize;
                var filtered = sourceResults.Where(x => AvatarMatchesSearch(x, input)).ToList();
                AddDedupedAvatarResults([new AvatarDatabaseSearchResult(filtered, sourcePage, sourceHasMore, DateTimeOffset.UtcNow)], session.Results, session.ByDuplicateKey);
                session.NextSourcePage++;
                session.HasMore = sourceHasMore;
                if (sourceResults.Count == 0) break;
            }

            var skip = (page - 1) * limit;
            var results = session.Results.Skip(skip).Take(limit).ToList();
            cancellationToken.ThrowIfCancellationRequested();
            if (vrchat is not null) await HydrateVrChatResultsAsync(results, vrchat, cancellationToken);
            var result = new AvatarDatabaseSearchResult(results, page, session.HasMore || session.Results.Count > skip + limit, DateTimeOffset.UtcNow);
            Cache[cacheKey] = result;
            return result;
        }
        finally
        {
            session.Gate.Release();
        }
    }

    private static RemoteAvatarSearchSession GetRemoteAvatarSearchSession(AvatarSearchInput input, int limit)
    {
        var key = RemoteVrcxCacheKey(input, 0, limit);
        lock (RemoteAvatarSearchSessionsGate)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var expired in RemoteAvatarSearchSessions
                .Where(pair => now - pair.Value.LastUsedAt >= TimeSpan.FromMinutes(3) && pair.Value.Gate.CurrentCount > 0)
                .Select(pair => pair.Key)
                .ToList())
            {
                RemoteAvatarSearchSessions.Remove(expired);
            }

            if (!RemoteAvatarSearchSessions.TryGetValue(key, out var session))
            {
                session = new RemoteAvatarSearchSession();
                RemoteAvatarSearchSessions[key] = session;
            }

            return session;
        }
    }

    private static async Task<AvatarDatabaseCountResult> CountRemoteVrcxAsync(AvatarSearchInput input, VrChatClient? vrchat, CancellationToken cancellationToken = default)
    {
        var query = input.Query?.Trim() ?? "";
        if (query.Length > 0 && query.Length < 3 && !IsAuthorIdOnlySearch(input) && !HasOptionFilter(input)) throw new InvalidOperationException("Enter at least 3 characters to search the VRCX-compatible remote database.");
        if (!HasSearchField(input)) throw new InvalidOperationException("Enable at least one search field.");
        var countKey = RemoteVrcxCacheKey(input, 1, DatabaseFullSearchPageLimit * VrcxRemotePageSize) + "\nfull-scan";
        if (CountCache.TryGetValue(countKey, out var cached) && DateTimeOffset.UtcNow - cached.CachedAt < TimeSpan.FromMinutes(3)) return cached;

        var count = new AvatarDatabaseCountResult(query, (await LoadRemoteVrcxAvatarWindowAsync(input, DatabaseFullSearchPageLimit, cancellationToken)).Count, DateTimeOffset.UtcNow);
        CountCache[countKey] = count;
        return count;
    }

    private static async Task<List<AvatarInput>> LoadRemoteVrcxAvatarsAsync(AvatarSearchInput input, int page, int limit, CancellationToken cancellationToken = default)
    {
        var url = RemoteVrcxUrl(input, page, Math.Clamp(limit, 1, VrcxRemotePageSize));
        var body = await GetRemoteVrcxStringAsync(url, cancellationToken);
        using var document = JsonDocument.Parse(body);
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidOperationException("Remote VRCX-compatible database returned an unexpected response.");
        var results = document.RootElement
            .EnumerateArray()
            .Select(ReadRemoteVrcxAvatar)
            .Where(x => !string.IsNullOrWhiteSpace(x.AvatarId))
            .ToList();
        return results;
    }

    private static async Task<string> GetRemoteVrcxStringAsync(string url, CancellationToken cancellationToken = default)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var response = await VrcxRemoteHttp.GetAsync(url, cancellationToken);
            var body = await response.Content.ReadAsStringAsync();
            if (response.IsSuccessStatusCode) return body;
            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 3)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(800 * attempt), cancellationToken);
                continue;
            }
            throw new InvalidOperationException($"Remote VRCX-compatible database request failed ({(int)response.StatusCode}).");
        }

        throw new InvalidOperationException("Remote VRCX-compatible database request failed.");
    }

    private static async Task<List<AvatarInput>> LoadRemoteVrcxAvatarWindowAsync(AvatarSearchInput input, int maxPages, CancellationToken cancellationToken = default)
    {
        var avatars = new List<AvatarInput>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var page = 1; page <= Math.Max(1, maxPages); page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var results = await LoadRemoteVrcxAvatarsAsync(input, page, VrcxRemotePageSize, cancellationToken);
            foreach (var avatar in results)
            {
                if (!AvatarMatchesSearch(avatar, input)) continue;
                var key = string.IsNullOrWhiteSpace(avatar.AvatarId) ? avatar.Id : avatar.AvatarId;
                if (!string.IsNullOrWhiteSpace(key) && seen.Add(key)) avatars.Add(avatar);
            }
            if (results.Count < VrcxRemotePageSize) break;
        }
        return avatars;
    }

    private static AvatarInput ReadRemoteVrcxAvatar(JsonElement item)
    {
        var id = ReadString(item, "id");
        var name = ReadString(item, "name");
        var authorId = ReadString(item, "authorId");
        var authorName = ReadString(item, "authorName");
        var description = ReadString(item, "description");
        var imageUrl = FirstString(item, "imageUrl", "thumbnailImageUrl", "image", "thumbnail");
        var thumbnailImageUrl = FirstString(item, "thumbnailImageUrl", "imageUrl", "thumbnail", "image");
        var createdAt = FirstString(item, "createdAt", "created_at");
        var updatedAt = FirstString(item, "updatedAt", "updated_at");
        var tags = RemoteVrcxTags(item);

        return new AvatarInput
        {
            AvatarId = id,
            Name = string.IsNullOrWhiteSpace(name) ? id : name,
            Description = description,
            AuthorId = authorId,
            AuthorName = authorName,
            ImageUrl = imageUrl,
            ThumbnailImageUrl = string.IsNullOrWhiteSpace(thumbnailImageUrl) ? imageUrl : thumbnailImageUrl,
            ReleaseStatus = string.IsNullOrWhiteSpace(FirstString(item, "releaseStatus", "release_status")) ? "public" : FirstString(item, "releaseStatus", "release_status"),
            Platforms = tags,
            Tags = tags,
            SourceUrl = string.IsNullOrWhiteSpace(id) ? VrcxRemoteDatabaseUrl : $"https://vrchat.com/home/avatar/{id}",
            Notes = "Found in the remote VRCX-compatible avatar database.",
            RawJson = item.GetRawText(),
            Source = "avatar-database",
            RemoteCreatedAt = createdAt,
            RemoteUpdatedAt = string.IsNullOrWhiteSpace(updatedAt) ? createdAt : updatedAt
        };
    }

    private static string RemoteVrcxUrl(AvatarSearchInput input, int page, int limit)
    {
        var parameters = new List<string> { $"n={limit}", $"page={Math.Max(0, page - 1)}" };
        if (input.SearchAuthor && !string.IsNullOrWhiteSpace(input.AuthorId)) parameters.Add($"authorId={Uri.EscapeDataString(input.AuthorId.Trim())}");
        else parameters.Add($"search={Uri.EscapeDataString(string.IsNullOrWhiteSpace(input.Query) ? "avatar" : input.Query.Trim())}");
        return $"{VrcxRemoteDatabaseUrl}?{string.Join("&", parameters)}";
    }

    private static string RemoteVrcxCacheKey(AvatarSearchInput input, int page, int limit) =>
        $"vrcx-remote\n{VrcxRemoteDatabaseUrl}\n{input.Query?.Trim() ?? ""}\n{input.AvatarQuery?.Trim() ?? ""}\n{input.AuthorQuery?.Trim() ?? ""}\n{input.AuthorId?.Trim() ?? ""}\n{input.ExactAuthorName}\n{input.SearchAvatar}\n{input.SearchAuthor}\n{input.SearchDescription}\n{input.SearchTags}\n{input.SearchMode}\n{input.PlatformFilters}\n{input.Sort}\n{page}\n{limit}";

    private static string RemoteVrcxTags(JsonElement item)
    {
        if (!item.TryGetProperty("performance", out var performance) || performance.ValueKind != JsonValueKind.Object) return "remote vrcx-compatible";
        var tags = new List<string> { "remote vrcx-compatible" };
        foreach (var platform in new[] { ("pc_rating", "PC"), ("android_rating", "Android"), ("ios_rating", "iOS") })
        {
            var rating = ReadString(performance, platform.Item1);
            if (!string.IsNullOrWhiteSpace(rating)) tags.Add($"{platform.Item2}: {rating}");
        }
        if (ReadString(performance, "has_impostor").Equals("true", StringComparison.OrdinalIgnoreCase)) tags.Add("Impostor");
        return string.Join(", ", tags.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private static HttpClient CreateAvtrZipHttpClient()
    {
        // No redirects: the key must not travel to another address.
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(AvtrZipGatewayBaseUrl),
            Timeout = TimeSpan.FromSeconds(25)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("VRCNeph/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return client;
    }

    private static HttpClient CreatePasHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("VRCNeph/1.0");
        return client;
    }
    private static HttpClient CreateVrcxRemoteHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        // The VRCX-compatible endpoint returns Cloudflare 520 responses when a
        // desktop client impersonates a browser and sends a vrcx.app referrer.
        var assembly = Assembly.GetExecutingAssembly();
        var appVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
            ?? assembly.GetName().Version?.ToString(3)
            ?? "0.0.0";
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"VRCNeph/{appVersion} ({VrcxRemoteContact})");
        return client;
    }
    private static string FirstString(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            var value = ReadString(element, name);
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }
        return "";
    }
    private static int ReadNestedCode(JsonElement root, string first, string second, string third)
    {
        if (!root.TryGetProperty(first, out var one) || !one.TryGetProperty(second, out var two)) return -1;
        return ReadInt(two, third, -1);
    }
    private static int ReadNestedInt(JsonElement root, string first, string second)
    {
        if (!root.TryGetProperty(first, out var nested)) return 0;
        return ReadInt(nested, second);
    }
    private static int ReadCode(JsonElement element, string name) => element.TryGetProperty("codes", out var codes) ? ReadInt(codes, name, -1) : -1;
    private static int ReadInt(JsonElement element, string name, int fallback = 0)
    {
        if (!element.TryGetProperty(name, out var value)) return fallback;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out number)) return number;
        return fallback;
    }
    private static string ReadString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return "";
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number => value.ToString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => ""
        };
    }

    private static async Task<AvatarInput?> ResolveRemoteVrcxAvatarByImageAsync(string term, string imageKey, string imageUrl)
    {
        if (string.IsNullOrWhiteSpace(term) || term.Length < 3) return null;
        var input = new AvatarSearchInput(term, Limit: VrcxRemotePageSize, Page: 1, SearchAvatar: true, SearchAuthor: true, SearchDescription: true, SearchTags: true, Provider: "vrcx");
        for (var page = 1; page <= 5; page++)
        {
            var results = await LoadRemoteVrcxAvatarsAsync(input, page, VrcxRemotePageSize);
            var match = results.FirstOrDefault(avatar => AvatarImageMatches(avatar, imageKey, imageUrl));
            if (match is not null) return match;
            if (results.Count < VrcxRemotePageSize) break;
        }

        return null;
    }

    private static bool AvatarImageMatches(AvatarInput avatar, string imageKey, string imageUrl)
    {
        var terms = ResolveImageLookupTerms(imageKey, imageUrl).ToList();
        if (terms.Count == 0) return false;
        return new[] { avatar.ImageUrl, avatar.ThumbnailImageUrl }
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.ToLowerInvariant())
            .Any(value => terms.Any(term => value.Contains(term, StringComparison.OrdinalIgnoreCase)));
    }

    private static IEnumerable<string> ResolveImageSearchTerms(string imageKey, string name)
    {
        if (!string.IsNullOrWhiteSpace(imageKey)) yield return imageKey;
        if (!string.IsNullOrWhiteSpace(name) && !name.Equals("Current Avatar", StringComparison.OrdinalIgnoreCase)) yield return name;
    }

    private static IEnumerable<string> ResolveImageLookupTerms(string imageKey, string imageUrl)
    {
        if (!string.IsNullOrWhiteSpace(imageKey)) yield return imageKey;
        var normalized = imageUrl?.Trim();
        if (!string.IsNullOrWhiteSpace(normalized)) yield return normalized.Split('?', 2)[0];
    }

    private static string ImageFileKey(string url)
    {
        var match = Regex.Match(url ?? "", @"file_[0-9a-f-]+", RegexOptions.IgnoreCase);
        return match.Success ? match.Value.ToLowerInvariant() : "";
    }

    private static bool AvatarMatchesSearch(AvatarInput avatar, AvatarSearchInput input)
    {
        var avatarQuery = input.AvatarQuery?.Trim() ?? "";
        var authorQuery = input.AuthorQuery?.Trim() ?? "";
        if (!string.IsNullOrWhiteSpace(avatarQuery) || !string.IsNullOrWhiteSpace(authorQuery))
        {
            var avatarMatches = string.IsNullOrWhiteSpace(avatarQuery)
                || (input.SearchAvatar && TextMatches(avatarQuery, input.SearchMode, avatar.Name, avatar.AvatarId, avatar.Id))
                || (input.SearchDescription && TextMatches(avatarQuery, input.SearchMode, avatar.Description))
                || (input.SearchTags && TextMatches(avatarQuery, input.SearchMode, avatar.Tags, avatar.Notes));
            var authorMatches = string.IsNullOrWhiteSpace(authorQuery)
                || (!string.IsNullOrWhiteSpace(input.AuthorId) && string.Equals(input.AuthorId.Trim(), avatar.AuthorId?.Trim(), StringComparison.OrdinalIgnoreCase))
                || AuthorMatches(avatar, authorQuery, input);
            if (!avatarMatches || !authorMatches) return false;
            return MatchesPlatformFilters(MergeTagText(avatar.Platforms, avatar.Tags), input);
        }

        if (IsAuthorIdOnlySearch(input)) return true;
        var query = input.Query?.Trim() ?? "";
        var textMatches = string.IsNullOrWhiteSpace(query);
        if (input.SearchAvatar && TextMatches(query, input.SearchMode, avatar.Name, avatar.AvatarId, avatar.Id)) textMatches = true;
        if (input.SearchAuthor && AuthorMatches(avatar, query, input)) textMatches = true;
        if (input.SearchDescription && TextMatches(query, input.SearchMode, avatar.Description)) textMatches = true;
        if (input.SearchTags && TextMatches(query, input.SearchMode, avatar.Tags, avatar.Notes)) textMatches = true;
        if (!textMatches) return false;
        return MatchesPlatformFilters(MergeTagText(avatar.Platforms, avatar.Tags), input);
    }

    private static bool TextMatches(string query, string mode, params string?[] values)
    {
        var needle = query.Trim();
        if (string.IsNullOrWhiteSpace(needle)) return true;
        var haystacks = values.Select(value => value?.Trim() ?? "").Where(value => !string.IsNullOrWhiteSpace(value)).ToList();
        if (haystacks.Count == 0) return false;
        mode = NormalizeSearchMode(mode);
        if (mode == "allWords")
        {
            var combined = string.Join(" ", haystacks);
            return SearchWords(needle).All(word => combined.Contains(word, StringComparison.OrdinalIgnoreCase));
        }
        return haystacks.Any(value => mode switch
        {
            "exact" => value.Equals(needle, StringComparison.OrdinalIgnoreCase),
            "startsWith" => value.StartsWith(needle, StringComparison.OrdinalIgnoreCase),
            "endsWith" => value.EndsWith(needle, StringComparison.OrdinalIgnoreCase),
            _ => value.Contains(needle, StringComparison.OrdinalIgnoreCase)
        });
    }

    private static bool AuthorMatches(AvatarInput avatar, string query, AvatarSearchInput input) =>
        input.ExactAuthorName
            ? string.Equals(query.Trim(), avatar.AuthorName?.Trim(), StringComparison.OrdinalIgnoreCase)
            : TextMatches(query, input.SearchMode, avatar.AuthorName, avatar.AuthorId);

    private static bool AuthorNameMatches(string query, string authorName, AvatarSearchInput input) =>
        input.ExactAuthorName
            ? string.Equals(query.Trim(), authorName.Trim(), StringComparison.OrdinalIgnoreCase)
            : TextMatches(query, input.SearchMode, authorName);

    private static string NormalizeSearchMode(string? mode) => (mode ?? "").Trim() switch
    {
        "exact" => "exact",
        "startsWith" => "startsWith",
        "endsWith" => "endsWith",
        "allWords" => "allWords",
        _ => "phrase"
    };

    private static List<string> SearchWords(string query) =>
        query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(word => word.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static bool MatchesPlatformFilters(string value, AvatarSearchInput input)
    {
        var filters = OptionFilterValues(input.PlatformFilters);
        if (filters.Count == 0) return true;
        return filters.SelectMany(PlatformFilterAliases).Any(filter => TextMatches(filter, "phrase", value));
    }

    private static IEnumerable<string> PlatformFilterAliases(string value)
    {
        yield return value;
        if (value.Equals("android", StringComparison.OrdinalIgnoreCase)) yield return string.Concat("qu", "est");
    }

    private static List<string> OptionFilterValues(string? value) =>
        (value ?? "")
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static bool HasTextSearchField(AvatarSearchInput input) => input.SearchAvatar || input.SearchAuthor || input.SearchDescription || input.SearchTags;
    private static bool HasOptionFilter(AvatarSearchInput input) => OptionFilterValues(input.PlatformFilters).Count > 0;
    private static bool HasSearchField(AvatarSearchInput input) => HasTextSearchField(input) || HasOptionFilter(input);
    private static bool IsAuthorIdOnlySearch(AvatarSearchInput input) =>
        input.SearchAuthor && !input.SearchAvatar && !input.SearchDescription && !input.SearchTags && !HasOptionFilter(input)
        && !string.IsNullOrWhiteSpace(input.AuthorId)
        && string.IsNullOrWhiteSpace(input.AvatarQuery)
        && string.IsNullOrWhiteSpace(input.AuthorQuery);
}

internal sealed class SteamVrControllerPoller : IDisposable
{
    private const uint VrApplicationBackground = 3;
    private const uint TrackedDeviceClassController = 2;
    private const uint ControllerRoleLeft = 1;
    private const uint ControllerRoleRight = 2;
    private const int ControllerStateMethodIndex = 37;
    private readonly string _binding;
    private readonly Action _callback;
    private readonly CancellationTokenSource _stop = new();
    private Thread? _thread;
    private int _disposed;

    public SteamVrControllerPoller(string binding, Action callback)
    {
        _binding = NormalizeBinding(binding);
        _callback = callback;
    }

    public static string NormalizeBinding(string? binding)
    {
        var parts = (binding ?? "").Split(':', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !int.TryParse(parts[1], out var button) || button is < 0 or > 63) return "";
        var role = parts[0].ToLowerInvariant() switch
        {
            "left" or "1" => "left",
            "right" or "2" => "right",
            _ => ""
        };
        return string.IsNullOrWhiteSpace(role) ? "" : $"{role}:{button}";
    }

    public static async Task<SteamVrControllerBindingCapture> CaptureAsync(TimeSpan timeout)
    {
        return await Task.Run(() => CaptureBlocking(timeout));
    }

    public void Start()
    {
        if (string.IsNullOrWhiteSpace(_binding)) return;
        _thread = new Thread(PollLoop) { IsBackground = true, Name = "VRCNeph SteamVR Input" };
        _thread.Start();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        if (_thread is not null && _thread.IsAlive) _thread.Join(TimeSpan.FromMilliseconds(500));
        _stop.Dispose();
    }

    private void PollLoop()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                using var session = SteamVrSession.TryCreate();
                if (session is null)
                {
                    _stop.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(2));
                    continue;
                }
                var previous = new Dictionary<uint, ulong>();
                while (!_stop.IsCancellationRequested)
                {
                    foreach (var controller in session.ReadControllers())
                    {
                        previous.TryGetValue(controller.Index, out var oldPressed);
                        previous[controller.Index] = controller.Pressed;
                        if ((controller.Pressed & ~oldPressed) == 0) continue;
                        if (BindingMatches(_binding, controller.Role, controller.Pressed & ~oldPressed)) _callback();
                    }
                    _stop.Token.WaitHandle.WaitOne(20);
                }
            }
        }
        catch
        {
        }
    }

    private static SteamVrControllerBindingCapture CaptureBlocking(TimeSpan timeout)
    {
        using var session = SteamVrSession.TryCreate();
        if (session is null) throw new InvalidOperationException("SteamVR is not running or its controller interface is unavailable.");
        var previous = new Dictionary<uint, ulong>();
        foreach (var controller in session.ReadControllers()) previous[controller.Index] = controller.Pressed;
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            foreach (var controller in session.ReadControllers())
            {
                previous.TryGetValue(controller.Index, out var oldPressed);
                previous[controller.Index] = controller.Pressed;
                var rising = controller.Pressed & ~oldPressed;
                if (rising == 0) continue;
                var button = FirstSetBit(rising);
                if (button < 0) continue;
                var binding = BindingFor(controller.Role, button);
                return new(binding, DisplayFor(controller.Role, button));
            }
            Thread.Sleep(20);
        }
        throw new TimeoutException("No SteamVR controller button was pressed.");
    }

    private static bool BindingMatches(string binding, uint role, ulong pressed)
    {
        var parts = binding.Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[1], out var button) || button is < 0 or > 63) return false;
        var roleName = role == ControllerRoleLeft ? "left" : role == ControllerRoleRight ? "right" : "";
        return roleName == parts[0] && (pressed & (1UL << button)) != 0;
    }

    private static string BindingFor(uint role, int button) => $"{(role == ControllerRoleLeft ? "left" : "right")}:{button}";

    private static string DisplayFor(uint role, int button) => $"{(role == ControllerRoleLeft ? "Left" : "Right")} Controller • {button switch
    {
        0 => "System",
        1 => "Application/Menu",
        2 => "Grip / A",
        3 => "D-pad Left",
        4 => "D-pad Up",
        5 => "D-pad Right",
        6 => "D-pad Down",
        7 => "A",
        31 => "Proximity",
        32 => "Trackpad",
        33 => "Trigger",
        34 => "Axis 2",
        35 => "Joystick",
        36 => "Axis 4",
        _ => $"Button {button}"
    }}";

    private static int FirstSetBit(ulong value)
    {
        for (var index = 0; index < 64; index++) if ((value & (1UL << index)) != 0) return index;
        return -1;
    }

    internal readonly record struct ControllerSnapshot(uint Index, uint Role, ulong Pressed);

    private sealed class SteamVrSession : IDisposable
    {
        private readonly nint _module;
        private readonly nint _system;
        private readonly GetControllerStateDelegate _getControllerState;
        private readonly GetTrackedDeviceClassDelegate _getTrackedDeviceClass;
        private readonly GetControllerRoleDelegate _getControllerRole;
        private readonly ShutdownDelegate _shutdown;
        private bool _disposed;

        private SteamVrSession(nint module, nint system, GetControllerStateDelegate getControllerState, GetTrackedDeviceClassDelegate getTrackedDeviceClass, GetControllerRoleDelegate getControllerRole, ShutdownDelegate shutdown)
        {
            _module = module;
            _system = system;
            _getControllerState = getControllerState;
            _getTrackedDeviceClass = getTrackedDeviceClass;
            _getControllerRole = getControllerRole;
            _shutdown = shutdown;
        }

        public static SteamVrSession? TryCreate()
        {
            foreach (var path in CandidateDllPaths())
            {
                nint module = 0;
                try
                {
                    module = LoadLibraryEx(path, 0, 0x00000008);
                    if (module == 0) continue;
                    var init = GetExport<InitDelegate>(module, "VR_InitInternal");
                    var getInterface = GetExport<GetInterfaceDelegate>(module, "VR_GetGenericInterface");
                    var shutdown = GetExport<ShutdownDelegate>(module, "VR_ShutdownInternal");
                    if (init is null || getInterface is null || shutdown is null)
                    {
                        FreeLibrary(module);
                        continue;
                    }
                    uint initError = 0;
                    init(ref initError, VrApplicationBackground);
                    if (initError != 0)
                    {
                        FreeLibrary(module);
                        continue;
                    }
                    nint system = 0;
                    foreach (var version in new[] { "IVRSystem_026", "IVRSystem_025", "IVRSystem_024", "IVRSystem_023", "IVRSystem_022" })
                    {
                        uint interfaceError = 0;
                        system = getInterface(version, ref interfaceError);
                        if (system != 0 && interfaceError == 0) break;
                    }
                    if (system == 0)
                    {
                        shutdown();
                        FreeLibrary(module);
                        continue;
                    }
                    var vtable = Marshal.ReadIntPtr(system);
                    var getControllerState = GetVTableDelegate<GetControllerStateDelegate>(vtable, ControllerStateMethodIndex);
                    var getTrackedDeviceClass = GetVTableDelegate<GetTrackedDeviceClassDelegate>(vtable, 20);
                    var getControllerRole = GetVTableDelegate<GetControllerRoleDelegate>(vtable, 19);
                    return new SteamVrSession(module, system, getControllerState, getTrackedDeviceClass, getControllerRole, shutdown);
                }
                catch
                {
                    if (module != 0) FreeLibrary(module);
                }
            }
            return null;
        }

        internal List<ControllerSnapshot> ReadControllers()
        {
            var result = new List<ControllerSnapshot>();
            for (uint index = 0; index < 64; index++)
            {
                if (_getTrackedDeviceClass(index) != TrackedDeviceClassController) continue;
                var state = default(VrControllerState);
                if (!_getControllerState(index, ref state, (uint)Marshal.SizeOf<VrControllerState>())) continue;
                result.Add(new ControllerSnapshot(index, _getControllerRole(index), state.Pressed));
            }
            return result;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _shutdown(); } catch { }
            if (_module != 0) FreeLibrary(_module);
        }

        private static T GetVTableDelegate<T>(nint vtable, int index) where T : Delegate
        {
            var function = Marshal.ReadIntPtr(vtable, index * IntPtr.Size);
            if (function == 0) throw new InvalidOperationException("SteamVR interface method is unavailable.");
            return Marshal.GetDelegateForFunctionPointer<T>(function);
        }

        private static T? GetExport<T>(nint module, string name) where T : Delegate
        {
            var function = GetProcAddress(module, name);
            return function == 0 ? null : Marshal.GetDelegateForFunctionPointer<T>(function);
        }

        private static IEnumerable<string> CandidateDllPaths()
        {
            var roots = new List<string>
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
            };
            try
            {
                var installPath = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
                if (!string.IsNullOrWhiteSpace(installPath)) roots.Add(installPath);
            }
            catch { }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in roots.Where(value => !string.IsNullOrWhiteSpace(value)))
            {
                var path = Path.Combine(root, "steamapps", "common", "SteamVR", "bin", "win64", "openvr_api.dll");
                if (seen.Add(path) && File.Exists(path)) yield return path;
            }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        private struct VrControllerState
        {
            public uint PacketNumber;
            public ulong Pressed;
            public ulong Touched;
            public ControllerAxis Axis0;
            public ControllerAxis Axis1;
            public ControllerAxis Axis2;
            public ControllerAxis Axis3;
            public ControllerAxis Axis4;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ControllerAxis { public float X; public float Y; }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate nint InitDelegate(ref uint error, uint applicationType);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate nint GetInterfaceDelegate([MarshalAs(UnmanagedType.LPStr)] string version, ref uint error);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ShutdownDelegate();
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] [return: MarshalAs(UnmanagedType.I1)] private delegate bool GetControllerStateDelegate(uint index, ref VrControllerState state, uint stateSize);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint GetTrackedDeviceClassDelegate(uint index);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint GetControllerRoleDelegate(uint index);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint LoadLibraryEx(string fileName, nint file, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)] private static extern nint GetProcAddress(nint module, string name);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool FreeLibrary(nint module);
    }
}

internal sealed class OverlayHotkeyPoller : IDisposable
{
    private const int HotkeyId = 0x4F31;
    private const string DefaultHotkey = "F8";
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModWin = 0x0008;
    private const int WmClose = 0x0010;
    private const int WmHotkey = 0x0312;
    private readonly Action _callback;
    private readonly HotkeyDefinition _hotkey;
    private readonly bool _registerGlobally;
    private readonly ManualResetEventSlim _ready = new(false);
    private Thread? _thread;
    private HotkeyWindow? _window;
    private int _disposed;

    public OverlayHotkeyPoller(string hotkey, Action callback, bool registerGlobally = true)
    {
        _callback = callback;
        _hotkey = ParseHotkey(hotkey) ?? ParseHotkey(DefaultHotkey)!;
        _registerGlobally = registerGlobally;
    }

    public static string NormalizeDisplayHotkey(string hotkey, string fallback = DefaultHotkey) =>
        (ParseHotkey(hotkey) ?? ParseHotkey(fallback) ?? ParseHotkey(DefaultHotkey)!).Display;

    public bool UsingGlobalRegistration => _window?.Registered == true;

    public void Start()
    {
        _thread = new Thread(RunMessageLoop) { IsBackground = true, Name = "VRCNeph Overlay Hotkey" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(2));
    }

    private void RunMessageLoop()
    {
        if (!_registerGlobally)
        {
            RunNonBlockingPoller();
            return;
        }

        try
        {
            _window = new HotkeyWindow(_hotkey, _callback);
            if (!_window.Registered)
            {
                // A different application may already own this combination.
                // Keep the overlay usable with the edge-triggered sampler,
                // but prefer RegisterHotKey whenever it is available because
                // it delivers exactly one callback per press.
                _window.Dispose();
                _window = null;
                RunNonBlockingPoller();
                return;
            }
            _ready.Set();
            Application.Run();
        }
        finally
        {
            _window?.Dispose();
            _window = null;
            _ready.Set();
        }
    }

    private void RunNonBlockingPoller()
    {
        var firedForCurrentPress = false;
        _ready.Set();
        try
        {
            while (Volatile.Read(ref _disposed) == 0)
            {
                var isPressed = IsHotkeyPressed();
                if (isPressed && !firedForCurrentPress)
                {
                    firedForCurrentPress = true;
                    _callback();
                }
                else if (!isPressed)
                {
                    firedForCurrentPress = false;
                }
                Thread.Sleep(15);
            }
        }
        finally
        {
            _ready.Set();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _window?.Close();
        if (_thread is not null && _thread.IsAlive) _thread.Join(TimeSpan.FromMilliseconds(300));
        _ready.Dispose();
    }

    private sealed class HotkeyWindow : NativeWindow, IDisposable
    {
        private readonly HotkeyDefinition _hotkey;
        private readonly Action _callback;
        private bool _registered;

        public bool Registered => _registered;

        public HotkeyWindow(HotkeyDefinition hotkey, Action callback)
        {
            _hotkey = hotkey;
            _callback = callback;
            CreateHandle(new CreateParams());
            _registered = RegisterHotKey(Handle, HotkeyId, _hotkey.Modifiers, _hotkey.VirtualKey);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmHotkey && m.WParam.ToInt32() == HotkeyId)
            {
                _callback();
                return;
            }
            if (m.Msg == WmClose)
            {
                Dispose();
                Application.ExitThread();
                return;
            }
            base.WndProc(ref m);
        }

        public void Close()
        {
            if (Handle != IntPtr.Zero)
            {
                PostMessage(Handle, WmClose, IntPtr.Zero, IntPtr.Zero);
                return;
            }
            Application.ExitThread();
        }

        public void Dispose()
        {
            if (_registered && Handle != IntPtr.Zero)
            {
                UnregisterHotKey(Handle, HotkeyId);
                _registered = false;
            }
            if (Handle != IntPtr.Zero) DestroyHandle();
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, int vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    internal sealed record HotkeyDefinition(uint Modifiers, int VirtualKey, string Display);

    private bool IsHotkeyPressed()
    {
        if (!IsKeyDown(_hotkey.VirtualKey)) return false;
        var modifiers = 0u;
        if (IsKeyDown(0x11)) modifiers |= ModControl;
        if (IsKeyDown(0x12)) modifiers |= ModAlt;
        if (IsKeyDown(0x10)) modifiers |= ModShift;
        if (IsKeyDown(0x5B) || IsKeyDown(0x5C)) modifiers |= ModWin;
        return modifiers == _hotkey.Modifiers;
    }

    private static bool IsKeyDown(int virtualKey) => (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    internal static HotkeyDefinition? ParseHotkey(string hotkey)
    {
        var parts = StringSplitHotkey(hotkey);
        if (parts.Count == 0) return null;
        uint modifiers = 0;
        var key = "";
        foreach (var part in parts)
        {
            var value = part.Trim();
            if (value.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) || value.Equals("Control", StringComparison.OrdinalIgnoreCase)) modifiers |= ModControl;
            else if (value.Equals("Alt", StringComparison.OrdinalIgnoreCase)) modifiers |= ModAlt;
            else if (value.Equals("Shift", StringComparison.OrdinalIgnoreCase)) modifiers |= ModShift;
            else if (value.Equals("Win", StringComparison.OrdinalIgnoreCase) || value.Equals("Windows", StringComparison.OrdinalIgnoreCase)) modifiers |= ModWin;
            else key = value;
        }
        if (string.IsNullOrWhiteSpace(key)) return null;
        var virtualKey = VirtualKeyFor(key);
        if (virtualKey == 0) return null;
        var labels = new List<string>();
        if ((modifiers & ModControl) != 0) labels.Add("Ctrl");
        if ((modifiers & ModAlt) != 0) labels.Add("Alt");
        if ((modifiers & ModShift) != 0) labels.Add("Shift");
        if ((modifiers & ModWin) != 0) labels.Add("Win");
        labels.Add(DisplayKey(key, virtualKey));
        return new HotkeyDefinition(modifiers, virtualKey, string.Join("+", labels));
    }

    private static List<string> StringSplitHotkey(string hotkey) =>
        String.IsNullOrWhiteSpace(hotkey) ? [] : hotkey.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();

    private static int VirtualKeyFor(string key)
    {
        var normalized = key.Trim().ToUpperInvariant();
        if (normalized.Length == 1)
        {
            var c = normalized[0];
            if (c is >= 'A' and <= 'Z') return c;
            if (c is >= '0' and <= '9') return c;
        }
        if (normalized.StartsWith("F", StringComparison.Ordinal) && int.TryParse(normalized[1..], out var f) && f is >= 1 and <= 24) return 0x70 + f - 1;
        return normalized switch
        {
            "SPACE" => 0x20,
            "TAB" => 0x09,
            "ESC" or "ESCAPE" => 0x1B,
            "INSERT" or "INS" => 0x2D,
            "DELETE" or "DEL" => 0x2E,
            "HOME" => 0x24,
            "END" => 0x23,
            "PAGEUP" or "PGUP" => 0x21,
            "PAGEDOWN" or "PGDN" => 0x22,
            _ => 0
        };
    }

    private static string DisplayKey(string key, int virtualKey)
    {
        if (virtualKey is >= 0x70 and <= 0x87) return $"F{virtualKey - 0x70 + 1}";
        var normalized = key.Trim();
        return normalized.Equals("Control", StringComparison.OrdinalIgnoreCase) ? "Ctrl"
            : normalized.Equals("Escape", StringComparison.OrdinalIgnoreCase) ? "Esc"
            : normalized.ToUpperInvariant();
    }
}

internal sealed class VrChatHotkeyInputBlocker : IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmSysKeyDown = 0x0104;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyUp = 0x0105;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModWin = 0x0008;
    private const uint WmQuit = 0x0012;
    private sealed record HotkeyBinding(OverlayHotkeyPoller.HotkeyDefinition Hotkey, Action Callback);
    private readonly HotkeyBinding[] _bindings;
    private readonly Func<bool> _isVrChatForeground;
    private readonly LowLevelKeyboardProc _hookProc;
    private readonly ManualResetEventSlim _ready = new(false);
    private Thread? _thread;
    private uint _threadId;
    private nint _hook;
    private int _disposed;
    private uint _suppressedVirtualKey;

    public VrChatHotkeyInputBlocker(IEnumerable<(string Hotkey, Action Callback)> hotkeys, Func<bool> isVrChatForeground)
    {
        _bindings = hotkeys
            .Select(binding => (Hotkey: OverlayHotkeyPoller.ParseHotkey(binding.Hotkey), binding.Callback))
            .Where(value => value.Hotkey is not null)
            .Select(value => new HotkeyBinding(value.Hotkey!, value.Callback))
            .ToArray();
        _isVrChatForeground = isVrChatForeground;
        _hookProc = HookCallback;
    }

    public void Start()
    {
        if (!OperatingSystem.IsWindows() || _bindings.Length == 0)
        {
            _ready.Set();
            return;
        }
        _thread = new Thread(RunMessageLoop) { IsBackground = true, Name = "VRCNeph VRChat hotkey input blocker" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(2));
    }

    private void RunMessageLoop()
    {
        _threadId = GetCurrentThreadId();
        _hook = SetWindowsHookEx(WhKeyboardLl, _hookProc, GetModuleHandle(null), 0);
        _ready.Set();
        try
        {
            while (Volatile.Read(ref _disposed) == 0)
            {
                var result = GetMessage(out var message, IntPtr.Zero, 0, 0);
                if (result <= 0) break;
                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }
        }
        finally
        {
            if (_hook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hook);
                _hook = IntPtr.Zero;
            }
        }
    }

    private nint HookCallback(int code, nint wParam, nint lParam)
    {
        if (code >= 0 && IsKeyboardMessage(wParam))
        {
            var info = Marshal.PtrToStructure<KeyboardHookData>(lParam);
            var isKeyDown = wParam == (nint)WmKeyDown || wParam == (nint)WmSysKeyDown;
            var isKeyUp = wParam == (nint)WmKeyUp || wParam == (nint)WmSysKeyUp;
            if (isKeyDown && _suppressedVirtualKey == info.VirtualKey)
            {
                return (nint)1;
            }
            if (isKeyDown && _isVrChatForeground() && TryGetMatchingBinding(info.VirtualKey, out var binding))
            {
                _suppressedVirtualKey = info.VirtualKey;
                try
                {
                    binding.Callback();
                }
                catch
                {
                    // The low-level hook must never throw into the OS input pipeline.
                }
                return (nint)1;
            }
            if (isKeyUp && _suppressedVirtualKey == info.VirtualKey)
            {
                _suppressedVirtualKey = 0;
                return (nint)1;
            }
        }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    private bool TryGetMatchingBinding(uint virtualKey, out HotkeyBinding binding)
    {
        var modifiers = CurrentModifiers();
        binding = _bindings.FirstOrDefault(hotkey => hotkey.Hotkey.VirtualKey == (int)virtualKey && hotkey.Hotkey.Modifiers == modifiers)!;
        return binding is not null;
    }

    private static uint CurrentModifiers()
    {
        var modifiers = 0u;
        if (IsKeyDown(0x11)) modifiers |= ModControl;
        if (IsKeyDown(0x12)) modifiers |= ModAlt;
        if (IsKeyDown(0x10)) modifiers |= ModShift;
        if (IsKeyDown(0x5B) || IsKeyDown(0x5C)) modifiers |= ModWin;
        return modifiers;
    }

    private static bool IsKeyboardMessage(nint message) =>
        message == (nint)WmKeyDown || message == (nint)WmSysKeyDown || message == (nint)WmKeyUp || message == (nint)WmSysKeyUp;

    private static bool IsKeyDown(int virtualKey) => (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_threadId != 0) PostThreadMessage(_threadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
        if (_thread is not null && _thread.IsAlive) _thread.Join(TimeSpan.FromMilliseconds(500));
        _ready.Dispose();
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint LowLevelKeyboardProc(int code, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardHookData
    {
        public uint VirtualKey;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public nint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public nint HWnd;
        public uint Message;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public System.Drawing.Point Point;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookEx(int hookType, LowLevelKeyboardProc callback, nint moduleHandle, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out NativeMessage message, nint hWnd, uint minFilter, uint maxFilter);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref NativeMessage message);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessage(ref NativeMessage message);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessage(uint threadId, uint message, nint wParam, nint lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? moduleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);
}

internal static class ProgramJson
{
    public static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
}

internal sealed record ApiRequest(string Id, string Command, JsonElement Payload);
internal sealed record ApiResponse(string? Id, bool Ok, object? Data, string? Error) { public static ApiResponse Success(string id, object? data) => new(id, true, data, null); public static ApiResponse Failure(string? id, string error) => new(id, false, null, error); }
internal sealed record OverlayBridgePipeRequest(string Id, string Command, JsonElement Payload);
internal sealed record OverlayBridgeResponseInput(string RequestId = "", bool Ok = false, JsonElement Data = default, string? Error = null);
internal sealed record AppEvent(string Event, object Data) { public static AppEvent Push(string name, object data) => new(name, data); }
internal sealed record VrChatPipelineStatus(bool Connected, string State, int EventsReceived, string LastEventType, string LastReceivedAt, int ReconnectAttempts, string LastError)
{
    public static readonly VrChatPipelineStatus Unavailable = new(false, "Unavailable", 0, "", "", 0, "");
    public static readonly VrChatPipelineStatus Stopped = new(false, "Stopped", 0, "", "", 0, "");
}
internal sealed record VrChatPipelineEvent(string Type, JsonElement Content, string ReceivedAt);
internal sealed record VrChatLiveLogEvent(string EventId, string Type, string Timestamp, string DisplayName, string UserId, string AvatarName, string AvatarId, string WorldName, string Location, string WorldId, string LogFile);
internal sealed class LibraryData { public List<AvatarGroup> Groups { get; set; } = []; public List<AvatarFavorite> Avatars { get; set; } = []; }
internal sealed class AvatarGroup { public string Id { get; set; } = ""; public string Name { get; set; } = ""; public string Description { get; set; } = ""; public string Icon { get; set; } = ""; public string BackgroundFolder { get; set; } = ""; public string BackgroundEffect { get; set; } = "global"; public string? SyncSource { get; set; } public int Order { get; set; } public bool? ReorderLocked { get; set; } public DateTimeOffset CreatedAt { get; set; } public DateTimeOffset UpdatedAt { get; set; } }
internal sealed class AvatarFavorite : AvatarInput { public int Order { get; set; } = -1; public DateTimeOffset CreatedAt { get; set; } public DateTimeOffset UpdatedAt { get; set; } }
internal sealed class GroupInput { public string Id { get; set; } = ""; public string Name { get; set; } = ""; public string Description { get; set; } = ""; public string Icon { get; set; } = ""; public string BackgroundFolder { get; set; } = ""; public string? BackgroundEffect { get; set; } }
internal sealed class GroupLockInput { public string Id { get; set; } = ""; public bool ReorderLocked { get; set; } = true; }
internal sealed class CopyGroupToExistingInput { public string Id { get; set; } = ""; public string TargetGroupId { get; set; } = ""; public bool Replace { get; set; } }
internal class AvatarInput { public string Id { get; set; } = ""; public string GroupId { get; set; } = ""; public string AvatarId { get; set; } = ""; public string Name { get; set; } = ""; public string Description { get; set; } = ""; public string AuthorId { get; set; } = ""; public string AuthorName { get; set; } = ""; public string ImageUrl { get; set; } = ""; public string ThumbnailImageUrl { get; set; } = ""; public string ImageOverridePath { get; set; } = ""; public string ReleaseStatus { get; set; } = ""; public string Version { get; set; } = ""; public string Platforms { get; set; } = ""; public string Tags { get; set; } = ""; public string SourceUrl { get; set; } = ""; public string Notes { get; set; } = ""; public string RawJson { get; set; } = ""; public string Source { get; set; } = ""; public string RemoteCreatedAt { get; set; } = ""; public string RemoteUpdatedAt { get; set; } = ""; public string RemoteFavoriteId { get; set; } = ""; }
internal sealed record AvatarEquipNotice(string AvatarId, string Name, string AuthorName, string ThumbnailImageUrl, string ImageUrl, string ImageOverridePath, string ReleaseStatus, string Platforms, string ThemeColor, string PanelColor, int PanelOpacity);
internal sealed record OverlayHostState(string Mode, AvatarEquipNotice? Notice = null, string Token = "", DateTimeOffset? ExpiresAt = null, bool PanelVisible = false)
{
    public static OverlayHostState Hidden { get; } = new("hidden");
    public static OverlayHostState Panel { get; } = new("panel", PanelVisible: true);
}
internal static class OverlayHostStateStore
{
    private static readonly object Gate = new();

    public static OverlayHostState Read()
    {
        lock (Gate)
        {
            try
            {
                if (!File.Exists(AppPaths.OverlayHostStatePath)) return OverlayHostState.Hidden;
                return JsonSerializer.Deserialize<OverlayHostState>(File.ReadAllText(AppPaths.OverlayHostStatePath), ProgramJson.Options) ?? OverlayHostState.Hidden;
            }
            catch { return OverlayHostState.Hidden; }
        }
    }

    public static void Write(OverlayHostState state)
    {
        lock (Gate)
        {
            Directory.CreateDirectory(AppPaths.RootDirectory);
            var serialized = JsonSerializer.Serialize(state, ProgramJson.Options);
            // FileSystemWatcher can report several events for one atomic
            // replacement. Do not replace the file when the state is already
            // identical; this keeps duplicate watcher notifications from
            // feeding a state-application loop.
            try
            {
                if (File.Exists(AppPaths.OverlayHostStatePath) &&
                    string.Equals(File.ReadAllText(AppPaths.OverlayHostStatePath), serialized, StringComparison.Ordinal))
                {
                    return;
                }
            }
            catch { }
            var temporaryPath = AppPaths.OverlayHostStatePath + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(temporaryPath, serialized);
            File.Move(temporaryPath, AppPaths.OverlayHostStatePath, true);
        }
    }
}
internal static class AvatarInputExtensions { public static string NameOrId(this AvatarInput avatar) => string.IsNullOrWhiteSpace(avatar.Name) ? avatar.AvatarId : avatar.Name; }
internal sealed class IdInput { public string Id { get; set; } = ""; public string Path { get; set; } = ""; }
internal sealed record OverlayMoveInput(int Dx = 0, int Dy = 0);
internal sealed record OverlayResizeInput(int Width = 360, int Height = 522, int Dx = 0, int Dy = 0, string Edges = "s");
internal sealed record OverlayLayout(
    int HostX,
    int HostY,
    int HostWidth,
    int HostHeight,
    int PanelX,
    int PanelY,
    int PanelWidth,
    int PanelHeight,
    int NoticeX,
    int NoticeY,
    int NoticeWidth,
    int NoticeHeight,
    bool PanelVisible,
    bool NoticeVisible)
{
    public static OverlayLayout Empty { get; } = new(0, 0, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, false, false);
}
internal sealed class IdsInput { public List<long> Ids { get; set; } = []; }
internal sealed class BackupRestoreInput { public string Path { get; set; } = ""; public string Mode { get; set; } = ""; }
internal sealed class ExportJsonInput { public string FileName { get; set; } = ""; public JsonElement Payload { get; set; } }
internal sealed class MoveAvatarInput { public string AvatarId { get; set; } = ""; public string GroupId { get; set; } = ""; }
internal sealed record CopyAvatarsInput(string GroupId, List<string> AvatarIds);
internal sealed record CopyAvatarsResult(LibraryData Library, List<string> CopiedLocalIds, List<string> SkippedLocalIds);
internal sealed class ReorderInput { public string Id { get; set; } = ""; public string GroupId { get; set; } = ""; public int Position { get; set; } = 1; }
internal sealed record AvatarOrderInput(string GroupId, List<string> AvatarIds);
internal sealed record SyncedAvatarOrderInput(string GroupId, List<string> AvatarIds);
internal sealed record SyncedAvatarOrderProgress(string GroupId, string Stage, string Message, int Completed, int Total);
internal sealed record SyncedAvatarOrderApplyResult(LibraryData Library, int Removed, int Added, string Tag, string BackupPath);
internal sealed record CleanLibraryExport(List<GroupFileSummary> Groups);
internal sealed record AccountBackupSocialData(List<VrChatFriendSummary> Friends, List<VrChatFriendSummary> FavoriteFriends, List<VrChatWorldSummary> FavoriteWorlds, List<VrChatFavoriteGroupSummary> FavoriteWorldGroups, List<VrChatWorldSummary> UploadedWorlds);
internal sealed record AccountBackupExport(DateTimeOffset CreatedAt, string Reason, int Retention, int GroupCount, int AvatarCount, List<GroupFileSummary> Groups, int FriendCount = 0, int FavoriteFriendCount = 0, int WorldCount = 0, int UploadedWorldCount = 0, List<VrChatFriendSummary>? Friends = null, List<VrChatFriendSummary>? FavoriteFriends = null, List<VrChatWorldSummary>? FavoriteWorlds = null, List<VrChatFavoriteGroupSummary>? FavoriteWorldGroups = null, List<VrChatWorldSummary>? UploadedWorlds = null);
internal sealed record GroupFileSummary(string Id, string Name, string Description, string Icon, string BackgroundFolder = "", string BackgroundEffect = "global", List<AvatarInput>? Avatars = null);
internal sealed record BackgroundInput(string GroupId = "");
internal sealed record AvatarImageChangeResult(bool Canceled, LibraryData? Library);
internal sealed record BackgroundImportResult(int Imported, int Skipped, string Folder);
internal sealed record BackgroundInfoResult(int GroupCount, int GlobalCount, string Folder, string Source);
internal sealed record BackgroundResult(string DataUrl, string Folder, string MediaType = "", string MimeType = "", string FileName = "", string Source = "global");
internal sealed record AppLogEntry(DateTimeOffset Timestamp, string Level, string Area, string Message, string Detail = "");
internal sealed record AppLogList(string Folder, List<AppLogEntry> Entries);
internal sealed record PersistedMessageSummary(string Id = "", string Type = "", string Title = "", string SenderUserId = "", string SenderUsername = "", string Message = "", string CreatedAt = "", bool Seen = false, string Direction = "", string RawJson = "");
internal sealed record MessageHistorySaveInput(List<PersistedMessageSummary> Items);
internal sealed record AppStateSaveInput(string Key, JsonElement Value);
internal sealed record SyncHealthResult(string DatabasePath, string? LastSyncAt, bool LastSyncSucceeded, string LastSyncSummary, string LastSyncError, int PendingActions, int FailedActions, int OpenConflicts, int MetadataChangesLast24Hours, int MetadataChangesTotal);
internal sealed class SyncActionRecordInput { public string Id { get; set; } = ""; public string Kind { get; set; } = ""; public string Label { get; set; } = ""; public string Status { get; set; } = ""; public int Attempt { get; set; } public string Error { get; set; } = ""; public string Payload { get; set; } = ""; }
internal sealed record SyncActionRecord(string Id, string Timestamp, string Kind, string Label, string Status, int Attempt, string Error, string Payload);
internal sealed record SyncActionListResult(List<SyncActionRecord> Actions);
internal sealed record SyncConflictRecord(long Id, string DetectedAt, string Kind, string GroupId, string GroupName, string AvatarId, string AvatarName, string Detail, bool Resolved);
internal sealed record SyncConflictListResult(List<SyncConflictRecord> Conflicts);
internal sealed record MetadataHistoryRecord(string ChangedAt, string AvatarId, string ChangeType, string OldName, string NewName, string OldAuthor, string NewAuthor, string OldStatus, string NewStatus, string OldRemoteUpdatedAt, string NewRemoteUpdatedAt);
internal sealed record MetadataHistoryListResult(List<MetadataHistoryRecord> Items);
internal sealed record DiagnosticItem(string Name, string Status, string Detail, string Level = "info", bool IsSource = false);
internal sealed record DiagnosticsResult(List<DiagnosticItem> Items);
internal sealed record ExportResult(string Path);
internal sealed record GroupClearResult(LibraryData Library, int Removed, string BackupPath);
internal sealed record SteamVrControllerBindingCapture(string Binding, string Display);
internal sealed record AppSettings(int GridSize = 10, int DatabaseGridSize = 10, string ThemeColor = "#303735", int BackgroundOpacity = 20, int PanelOpacity = 35, string PanelColor = "#303735", bool PanelColorSynced = true, bool BlurEnabled = true, string BackgroundEffect = "", bool OverlayEnabled = true, string OverlayHotkey = "F8", string DatabaseRandomHotkey = "Ctrl+R", string FavoriteRandomHotkey = "Ctrl+Alt+R", string DatabaseRandomVrBinding = "", string OverlayDefaultPanel = "avatars", int OverlayOpacity = 85, int OverlayScale = 100, int OverlayX = 8, int OverlayY = 8, int OverlayWidth = 360, int OverlayHeight = 522, int SchemaVersion = 18);
internal sealed record AvatarSearchInput(string Query, int Limit = 50, int Page = 1, string AuthorId = "", bool SearchAvatar = true, bool SearchAuthor = true, bool SearchDescription = true, bool SearchTags = true, string PlatformFilters = "", string Provider = "vrcx", string SearchMode = "phrase", List<string>? ExcludedAvatarIds = null, string Sort = "relevance", bool ExactAuthorName = false, string AvatarQuery = "", string AuthorQuery = "");
internal sealed record AvatarListResult(List<AvatarInput> Avatars);
internal sealed record AvatarImageResolveInput(string AvatarId = "", string ImageUrl = "", string Name = "", string UserId = "", string DisplayName = "");
internal sealed record AvatarDatabaseSearchResult(List<AvatarInput> Results, int Page, bool HasMore, DateTimeOffset CachedAt, int Total = 0);
internal sealed record AvatarDatabaseCountResult(string Query, int Total, DateTimeOffset CachedAt);
internal sealed record AvatarDatabaseCountProgress(int Discovered, bool Counting, bool Finished);
internal sealed record DatabaseSourceStatus(string Provider, string Name, bool Available, string Message);
internal sealed record DatabaseSourceStatusResult(DatabaseSourceStatus[] Sources);
internal sealed record PasUpdateStatus(bool HasLocalFile, bool HasUpdate, string LocalFileDate, string RemoteFileDate, long LocalBytes, long RemoteBytes, string Url, string Message);
internal sealed record AvtrZipSearchPage(AvatarDatabaseSearchResult Result, int TotalCount);
internal sealed record AvtrZipRandomBatch(List<AvatarInput> Results, int TotalCount, uint Seed);
internal sealed record PasDatabaseData(string Path, string PlatformLabel, string FileDate, int AvatarCount, int AuthorCount, int FileAvatarCount, int FileAuthorCount, byte[] DynamicBytes, byte[] AvatarIds, uint[] AuthorIds, string[] AvatarNames, string[] AuthorNames, string[] AvatarDescriptions, string[] AvatarTags);
internal sealed record PasDatabaseInfo(string Location, string FileDate, long ContentLength, DateTimeOffset? LastModifiedUtc, string ETag, int AvatarCount, int AuthorCount, int FileAvatarCount, int FileAuthorCount, bool HeaderVerified);
internal sealed record LoginInput(string Username, string Password);
internal sealed record TwoFactorInput(string Code, string Method);
internal sealed record VrChatProfileUpdateInput(string Status = "", string StatusDescription = "", string Bio = "", string BioLinks = "", string Pronouns = "");
internal sealed record VrChatAvatarUpdateInput(string Id = "", string? Name = null, string? Description = null, string? ReleaseStatus = null, List<string>? Tags = null, string? PrimaryStyle = null, string? SecondaryStyle = null);
internal sealed record VrChatAvatarImageInput(string AvatarId = "", string ImageData = "");
internal sealed record VrChatAvatarStyle(string Id, string Name);
internal sealed record VrChatAvatarStylesResult(List<VrChatAvatarStyle> Styles);
internal sealed record CurrentAvatarInput(string GroupId);
internal sealed record VrChatFavoriteChangeInput(string AvatarId, string GroupId);
internal sealed record WorldFavoriteInput(string Id = "", string Tag = "");
internal sealed record PageInput(int Limit = 100, int Offset = 0);
internal sealed record WorldSearchInput(string Query = "", int Limit = 50, int Offset = 0, string Mode = "", string Sort = "popularity", string Order = "descending", string ReleaseStatus = "");
internal sealed record WorldLaunchInput(string WorldId = "", string InstanceId = "", string Location = "");
internal sealed record VrChatReadinessInput(long LaunchedAt = 0);
internal sealed record WorldInstanceCreateInput(string WorldId = "", string Type = "private", string Region = "use", bool InviteCurrentInstanceFriends = false);
internal sealed record FriendInstanceInviteResult(int Matched, int Sent, int Failed, List<string> Failures);
internal sealed record WorldVisitHistoryInput(string WorldId = "", string InstanceId = "", string Location = "");
internal sealed record LatestWorldLocationResult(bool Found, string WorldName, string Location, string WorldId, string Timestamp, string Message);
internal sealed record PlayerActivityLogInput(int Limit = 250);
internal sealed record InviteMessageInput(string Type = "message");
internal sealed record InviteMessageUpdateInput(string Type = "message", int Slot = 0, string Message = "");
internal sealed record InviteMessageSummary(int Slot, string Message, string MessageType, bool CanBeUpdated, int RemainingCooldownMinutes);
internal sealed record InviteMessageListResult(List<InviteMessageSummary> Messages);
internal sealed record InviteUserInput(string UserId = "", string InstanceId = "", int MessageSlot = 0);
internal sealed record RequestInviteInput(string Id = "", int MessageSlot = 0);
internal sealed record ChatMessageInput(string UserId = "", string Message = "", string Mode = "auto");
internal sealed record ChatMessageResult(string UserId, string Message, string Mode, int MessageSlot);
internal sealed record UserModerationInput(string Id = "", string Type = "block");
internal sealed record EncounterHistoryInput(string UserId = "", string DisplayName = "");
internal sealed record VrChatSessionState(bool IsLoggedIn, bool RequiresTwoFactor, string[] TwoFactorMethods, VrChatUserSummary? User);
internal sealed record VrChatUserSummary(string Id, string DisplayName, string CurrentAvatarId, string CurrentAvatarImageUrl, string CurrentAvatarThumbnailImageUrl, string Status = "", string StatusDescription = "", string Location = "", string WorldId = "", string InstanceId = "", string HomeWorldId = "", string Bio = "", string DateJoined = "", string LastLogin = "", string DeveloperType = "", string Tags = "", string BioLinks = "", string Pronouns = "", string ProfileImageUrl = "", string UserIcon = "", string ProfilePicOverride = "", string ProfilePicOverrideThumbnail = "", string RawJson = "", string RepresentedGroupId = "", string RepresentedGroupName = "", string RepresentedGroupShortCode = "", string RepresentedGroupMemberCount = "", string RepresentedGroupImageUrl = "");
internal sealed record VrChatFriendSummary(string Id, string DisplayName, string Status, string StatusDescription, string Location, string WorldId, string ImageUrl, bool IsOnline = false, string Presence = "offline", string State = "", string Bio = "", string DateJoined = "", string LastLogin = "", string DeveloperType = "", string Tags = "", string RawJson = "", string ProfileImageUrl = "", string UserIcon = "", string ProfilePicOverride = "", string ProfilePicOverrideThumbnail = "", string CurrentAvatarId = "", string CurrentAvatarName = "", string CurrentAvatarImageUrl = "", string CurrentAvatarThumbnailImageUrl = "", string AllowAvatarCopying = "", string Pronouns = "", string AgeVerificationStatus = "", string LastPlatform = "", string RepresentedGroupId = "", string RepresentedGroupName = "", string RepresentedGroupShortCode = "", string RepresentedGroupMemberCount = "", string RepresentedGroupImageUrl = "", string BioLinks = "", bool IsFriend = false, bool IsBlocked = false, string FavoriteTags = "", string PresenceSource = "");
internal sealed record VrChatFriendListResult(List<VrChatFriendSummary> Friends, bool HasMore);
internal sealed record VrChatUserGroupSummary(string Id, string Name, string ShortCode, string MemberCount, string Description, string ImageUrl);
internal sealed record VrChatUserGroupsResult(List<VrChatUserGroupSummary> Groups);
internal sealed record VrChatGroupDetail(string Id, string Name, string ShortCode, string MemberCount, string Description, string IconUrl, string BannerUrl, string OwnerId, string OwnerName, string Privacy, string JoinState, string CreatedAt, string RawJson);
internal sealed record VrChatGroupMemberSummary(string UserId, string DisplayName, string Roles, string Status, string JoinedAt, string ImageUrl, string RawJson);
internal sealed record VrChatGroupMembersResult(List<VrChatGroupMemberSummary> Members);
internal sealed record VrChatWorldSummary(string Id, string Name, string AuthorName, string Description, string ImageUrl, int Occupants, int Favorites, string ReleaseStatus, int Capacity = 0, int Visits = 0, int PublicOccupants = 0, int PrivateOccupants = 0, string CreatedAt = "", string UpdatedAt = "", string RawJson = "", string FavoriteTags = "", List<VrChatWorldInstanceSummary>? Instances = null, string AuthorId = "", bool Unavailable = false);
internal sealed record VrChatWorldInstanceSummary(string Id, string Location, int Occupants, string Type, string Region, bool IsLocked, bool IsAgeRestricted, string GroupId = "", string GroupName = "");
internal sealed record VrChatWorldSearchResult(List<VrChatWorldSummary> Worlds, bool HasMore);
internal sealed record VrChatFavoriteGroupSummary(string Id, string Name, string DisplayName, string Type, string Visibility = "", string RawJson = "");
internal sealed record VrChatFavoriteGroupsResult(List<VrChatFavoriteGroupSummary> Groups, bool HasMore, int FavoriteGroupLimit = 4, int FavoritePerGroupLimit = 50);
internal sealed record VrChatFavoriteLimits(int AvatarGroupLimit, int WorldGroupLimit, int FriendGroupLimit, int AvatarPerGroupLimit, int WorldPerGroupLimit, int FriendPerGroupLimit)
{
    public static VrChatFavoriteLimits Default { get; } = new(1, 4, 4, 50, 50, 50);
}
internal sealed record VrChatCurrentLocationResult(string Location, string WorldId, string InstanceId, VrChatWorldSummary? World);
internal sealed record VrChatNotificationSummary(string Id, string Type, string SenderUserId, string SenderUsername, string Message, string CreatedAt, bool Seen, string RawJson);
internal sealed record VrChatNotificationListResult(List<VrChatNotificationSummary> Notifications, bool HasMore);
internal sealed record EncounterHistoryItem(string Timestamp, string Action, string DisplayName, string UserId, string WorldName, string Location, string LogFile);
internal sealed record EncounterHistoryResult(List<EncounterHistoryItem> Items);
internal sealed record PlayerActivityLogItem(string Timestamp, string Action, string DisplayName, string UserId, string WorldName, string Location, string WorldId, string LogFile);
internal sealed record PlayerActivityLogResult(List<PlayerActivityLogItem> Items);
internal sealed record LocalAvatarEncounter(string AvatarId, string AvatarName, string UserId, string DisplayName, string Timestamp, string WorldName, string Location, string WorldId, string LogFile);
internal sealed record WorldVisitHistoryItem(string Timestamp, string Action, string WorldName, string Location, string LogFile);
internal sealed record WorldVisitHistoryResult(List<WorldVisitHistoryItem> Items);
internal sealed record VrChatRemoteGroup(string Tag, string DisplayName, int SortOrder);
internal sealed record VrChatGroupedAvatar(string GroupTag, AvatarInput Avatar);
internal sealed record VrChatFavoriteRef(string AvatarId, string RemoteFavoriteId);
internal sealed record VrChatFavoriteRecompileResult(string Tag, int Removed, int Added);
internal sealed record VrChatFavoriteImport(List<VrChatRemoteGroup> Groups, List<VrChatGroupedAvatar> Avatars, List<VrChatGroupedAvatar> DeletedAvatars, int FavoriteGroupLimit);
internal sealed record DeletedAvatarMoveSummary(string Name, string Status);
internal sealed record VrChatSyncResult(LibraryData Library, int GroupsSynced, int AvatarsSynced, int MovedToDeleted, List<string> DeletedAvatarNames, List<DeletedAvatarMoveSummary> DeletedAvatarResults, int UpdatedAvatars, List<string> UpdatedAvatarNames, int UploadedAvatars, int FavoriteGroupLimit, int ConflictCount = 0, List<string>? ConflictSummaries = null);
internal sealed record PersistedCookieSession(List<PersistedCookie> Cookies);
internal sealed record PersistedCookie(string Name, string Value);
