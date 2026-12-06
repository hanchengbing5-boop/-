using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using TrayLink.Core.Config;
using TrayLink.Core.Models;
using Windows.Devices.Enumeration;
using Windows.Media.Audio;

namespace TrayLink.Services;

internal sealed record PhoneAudioDevice(string Id, string Name, string? Address, string? Container);

internal sealed class PhoneAudioReceiverService(SynchronizationContext ui, AppConfigService config) : IDisposable
{
    private const string AddressProperty = "System.Devices.Aep.DeviceAddress";
    private const string ContainerProperty = "System.Devices.Aep.ContainerId";
    private const string PairedProperty = "System.Devices.Aep.IsPaired";
    private static readonly string[] Properties = [AddressProperty, ContainerProperty, PairedProperty, "System.ItemNameDisplay"];
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim operations = new(1, 1);
    private readonly Dictionary<string, DeviceInformation> candidates = new(StringComparer.Ordinal);
    private DeviceWatcher? watcher;
    private AudioPlaybackConnection? connection;
    private TaskCompletionSource<bool>? initialEnumeration;
    private CancellationTokenSource? pendingOpen;
    private int requestVersion;
    private bool disposed, enumerating;

    public IReadOnlyList<PhoneAudioDevice> Devices { get; private set; } = [];
    public PhoneAudioDevice? Active { get; private set; }
    public bool IsEnumerating => enumerating;
    public bool IsConnecting { get; private set; }
    public string? Error { get; private set; }
    public event Action? Changed;

    public void Start()
    {
        if (disposed || watcher is not null) return;
        try
        {
            watcher = DeviceInformation.CreateWatcher(AudioPlaybackConnection.GetDeviceSelector(),
                Properties, DeviceInformationKind.AssociationEndpoint);
            watcher.Added += OnAdded;
            watcher.Updated += OnUpdated;
            watcher.Removed += OnRemoved;
            watcher.EnumerationCompleted += OnEnumerationCompleted;
            watcher.Stopped += OnStopped;
            initialEnumeration = new(TaskCreationOptions.RunContinuationsAsynchronously);
            enumerating = true;
            Error = null;
            watcher.Start();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            StopWatcher();
            Error = "Windows 蓝牙音频枚举暂不可用。";
            Trace.TraceWarning($"手机音频枚举启动失败：{ex.Message}");
        }
        Changed?.Invoke();
    }

    private void OnAdded(DeviceWatcher sender, DeviceInformation device) => Post(() =>
    {
        if (watcher != sender) return;
        candidates[device.Id] = device;
        PublishDevices();
    });

    private void OnUpdated(DeviceWatcher sender, DeviceInformationUpdate update) => Post(() =>
    {
        if (watcher != sender || !candidates.TryGetValue(update.Id, out var device)) return;
        device.Update(update);
        PublishDevices();
    });

    private void OnRemoved(DeviceWatcher sender, DeviceInformationUpdate update) => Post(() =>
    {
        if (watcher == sender && candidates.Remove(update.Id)) PublishDevices();
    });

    private void OnEnumerationCompleted(DeviceWatcher sender, object args) => Post(() =>
    {
        if (watcher != sender) return;
        enumerating = false;
        initialEnumeration?.TrySetResult(true);
        Trace.TraceInformation($"手机音频枚举完成，可用已配对设备 {Devices.Count} 个。");
        Changed?.Invoke();
        if (config.Current.AutoConnectPhoneAudio && Active is null &&
            config.Current.LastPhoneAudioDeviceId is { } last && Devices.Any(device => device.Id == last))
            _ = OpenConnectionAsync(last);
    });

    private void OnStopped(DeviceWatcher sender, object args) => Post(() =>
    {
        if (watcher != sender) return;
        StopWatcher();
        candidates.Clear();
        Devices = [];
        Error = "手机音频枚举已停止。重新打开手机音频面板可重试。";
        Changed?.Invoke();
    });

    private void PublishDevices()
    {
        var found = candidates.Values.Where(info =>
        {
            if (info.Properties?.GetValueOrDefault(PairedProperty) is bool paired) return paired;
            // Some A2DP endpoint objects do not expose Pairing. The dedicated selector
            // already limits those entries to Windows AudioPlaybackConnection candidates.
            return info.Pairing?.IsPaired ?? true;
        }).Select(ToDevice)
            .OrderBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(device => device.Id).ToArray();
        if (Devices.SequenceEqual(found)) return;
        Devices = found;
        Changed?.Invoke();
    }

    private static PhoneAudioDevice ToDevice(DeviceInformation info)
    {
        string? address = null;
        if (info.Properties?.GetValueOrDefault(AddressProperty) is string raw)
        {
            string normalized = raw.Replace(":", "").Replace("-", "");
            if (normalized.Length == 12 && normalized.All(Uri.IsHexDigit)) address = normalized;
        }
        string? container = info.Properties?.GetValueOrDefault(ContainerProperty) switch
        {
            Guid guid when guid != Guid.Empty => guid.ToString(),
            string text when Guid.TryParse(text, out Guid guid) && guid != Guid.Empty => guid.ToString(),
            _ => null
        };
        return new PhoneAudioDevice(info.Id, string.IsNullOrWhiteSpace(info.Name) ? "已配对手机" : info.Name, address, container);
    }

    public bool MatchesActive(DeviceInfo device) => Active is { } current &&
        (current.Container is not null && string.Equals(current.Container, device.Container, StringComparison.OrdinalIgnoreCase) ||
         current.Address is not null && string.Equals(device.Id, $"bluetooth:{current.Address}", StringComparison.OrdinalIgnoreCase));

    public async Task ConnectLastAsync(bool forceRestart = false)
    {
        if (disposed || config.Current.LastPhoneAudioDeviceId is not { } last) return;
        Start();
        if (IsEnumerating && initialEnumeration is { } ready)
        {
            try { await ready.Task.WaitAsync(TimeSpan.FromSeconds(10), lifetime.Token); }
            catch (OperationCanceledException) { return; }
            catch (TimeoutException) { }
        }
        if (!disposed) await OpenConnectionAsync(last, forceRestart);
    }

    public async Task<bool> OpenConnectionAsync(string deviceId, bool forceRestart = false)
    {
        if (disposed) return false;
        var target = Devices.FirstOrDefault(device => device.Id == deviceId)
            ?? (Active?.Id == deviceId ? Active : null);
        if (target is null)
        {
            Error = "当前未找到这部已配对手机。";
            Changed?.Invoke();
            return false;
        }
        if (!forceRestart && Active?.Id == deviceId && !IsConnecting) return true;

        var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        pendingOpen?.Cancel();
        pendingOpen = request;
        int version = ++requestVersion;
        IsConnecting = true;
        Error = null;
        Changed?.Invoke();
        bool acquired = false;
        try
        {
            await operations.WaitAsync(request.Token);
            acquired = true;
            ReleaseConnection();
            Changed?.Invoke();

            for (int attempt = 0; attempt < 3; attempt++)
            {
                request.Token.ThrowIfCancellationRequested();
                AudioPlaybackConnection? next = null;
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(8));
                    next = AudioPlaybackConnection.TryCreateFromId(deviceId);
                    if (next is null)
                    {
                        Error = "当前设备未开放 Windows 音频接收。";
                        break;
                    }
                    await next.StartAsync().AsTask(deadline.Token);
                    var result = await next.OpenAsync().AsTask(deadline.Token);
                    request.Token.ThrowIfCancellationRequested();
                    if (result.Status == AudioPlaybackConnectionOpenResultStatus.Success &&
                        next.State == AudioPlaybackConnectionState.Opened)
                    {
                        connection = next;
                        Active = target;
                        next.StateChanged += OnConnectionStateChanged;
                        next = null;
                        if (connection.State != AudioPlaybackConnectionState.Opened)
                        {
                            ReleaseConnection();
                            Error = "刚建立的手机音频通道已关闭。";
                        }
                        else
                        {
                            Remember(deviceId);
                            Error = null;
                            return true;
                        }
                    }
                    else Error = $"音频连接未打开（{result.Status}）。";
                }
                catch (OperationCanceledException) when (!request.IsCancellationRequested)
                {
                    Error = "手机音频连接超时。";
                }
                catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
                {
                    Error = "无法打开手机音频通道。";
                    Trace.TraceInformation($"手机音频连接失败：{ex.Message}");
                }
                finally { DisposeConnection(next); }
                if (attempt < 2) await Task.Delay(400 * (attempt + 1), request.Token);
            }
            return false;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { return false; }
        finally
        {
            if (acquired) operations.Release();
            if (pendingOpen == request) pendingOpen = null;
            request.Dispose();
            if (!disposed && version == requestVersion)
            {
                IsConnecting = false;
                Changed?.Invoke();
            }
        }
    }

    public async Task CloseConnectionAsync()
    {
        if (disposed) return;
        int version = ++requestVersion;
        pendingOpen?.Cancel();
        try { await operations.WaitAsync(lifetime.Token); }
        catch (OperationCanceledException) { return; }
        try
        {
            if (disposed || version != requestVersion) return;
            ReleaseConnection();
            IsConnecting = false;
            Error = null;
            Changed?.Invoke();
        }
        finally { operations.Release(); }
    }

    private void OnConnectionStateChanged(AudioPlaybackConnection source, object args) => Post(() =>
    {
        if (connection != source || source.State != AudioPlaybackConnectionState.Closed) return;
        var lost = Active;
        ReleaseConnection();
        Error = "手机音频通道已断开。";
        Changed?.Invoke();
        if (lost is not null && config.Current.AutoReconnectPhoneAudio)
            _ = ReconnectAsync(lost.Id, requestVersion, lifetime.Token);
    });

    private async Task ReconnectAsync(string deviceId, int expectedVersion, CancellationToken cancellation)
    {
        try
        {
            await Task.Delay(900, cancellation);
            if (expectedVersion == requestVersion && connection is null &&
                config.Current.AutoReconnectPhoneAudio)
                await OpenConnectionAsync(deviceId);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    private void Remember(string deviceId)
    {
        if (config.Current.LastPhoneAudioDeviceId == deviceId) return;
        try { config.Save(config.Current with { LastPhoneAudioDeviceId = deviceId }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"无法保存上次连接的手机：{ex.Message}");
        }
    }

    private void ReleaseConnection()
    {
        var old = connection;
        connection = null;
        Active = null;
        if (old is not null) old.StateChanged -= OnConnectionStateChanged;
        DisposeConnection(old);
    }

    private static void DisposeConnection(AudioPlaybackConnection? device)
    {
        try { device?.Dispose(); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { Trace.TraceInformation(ex.Message); }
    }

    private void Post(Action action) => ui.Post(_ =>
    {
        if (disposed) return;
        try { action(); }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            Trace.TraceWarning($"手机音频事件处理失败：{ex.Message}");
        }
    }, null);

    private void StopWatcher()
    {
        var old = watcher;
        watcher = null;
        enumerating = false;
        initialEnumeration?.TrySetResult(false);
        if (old is null) return;
        old.Added -= OnAdded; old.Updated -= OnUpdated; old.Removed -= OnRemoved;
        old.EnumerationCompleted -= OnEnumerationCompleted; old.Stopped -= OnStopped;
        try
        {
            if (old.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted) old.Stop();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { Trace.TraceInformation(ex.Message); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lifetime.Cancel();
        StopWatcher();
        ReleaseConnection();
        lifetime.Dispose();
    }
}
