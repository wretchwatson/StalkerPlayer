using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace StalkerPlayer.Player;

/// <summary>
/// libmpv yaşam döngüsü: create → option'lar → initialize → event thread.
/// Kapatma sırası önemli: önce mpv_terminate_destroy, sonra host HWND yok olur.
/// </summary>
public sealed class MpvController : IDisposable
{
    private readonly object _lifecycleLock = new();
    private IntPtr _handle;
    private Thread? _eventThread;
    private volatile bool _running;
    private volatile bool _disposed;
    private volatile bool _paused;
    private volatile bool _hasFile;

    /// <summary>UI thread'inden (Dispatcher) çağrılır; durum metni ve hata raporu için.</summary>
    public event Action<string>? StatusChanged;

    public event Action<double>? TimePositionChanged;

    public event Action<double>? DurationChanged;

    public event Action<bool>? PausedChanged;

    public event Action<double>? VolumeChanged;

    public event Action<bool>? MutedChanged;

    private readonly object _seekLock = new();
    private double? _pendingSeek;
    private double _volume = 100;
    private volatile bool _muted;

    public bool IsInitialized => !_disposed && _handle != IntPtr.Zero;

    public void Initialize(IntPtr hwnd, string? userAgent = null, IReadOnlyList<string>? httpHeaderFields = null)
    {
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_handle != IntPtr.Zero)
                return;

            _handle = MpvNative.Create();
            if (_handle == IntPtr.Zero)
                throw new InvalidOperationException("mpv_create null döndü. libmpv-2.dll bulunamadı mı?");

            SetOption("wid", hwnd.ToInt64().ToString(CultureInfo.InvariantCulture)); // initialize'dan ÖNCE
            SetOption("hwdec", "auto-safe");
            SetOption("keep-open", "yes");
            SetOption("input-default-bindings", "no");
            SetOption("terminal", "no");

            if (!string.IsNullOrWhiteSpace(userAgent))
                SetOption("user-agent", userAgent);
            if (httpHeaderFields is { Count: > 0 })
            {
                var errHeaders = MpvNative.SetOptionStringList(_handle, "http-header-fields", httpHeaderFields);
                if (errHeaders < 0)
                    StatusChanged?.Invoke($"option http-header-fields reddedildi ({errHeaders})");
            }

            var err = MpvNative.Initialize(_handle);
            if (err < 0)
            {
                var h = _handle;
                _handle = IntPtr.Zero;
                MpvNative.TerminateDestroy(h);
                throw new InvalidOperationException($"mpv_initialize başarısız: {err}");
            }

            MpvNative.ObserveProperty(_handle, 1, "time-pos", MpvNative.FormatDouble);
            MpvNative.ObserveProperty(_handle, 2, "duration", MpvNative.FormatDouble);
            MpvNative.ObserveProperty(_handle, 3, "pause", MpvNative.FormatFlag);
            MpvNative.ObserveProperty(_handle, 4, "volume", MpvNative.FormatDouble);
            MpvNative.ObserveProperty(_handle, 5, "mute", MpvNative.FormatFlag);

            _running = true;
            _eventThread = new Thread(EventLoop) { IsBackground = true, Name = "mpv-event" };
            _eventThread.Start();
        }

        StatusChanged?.Invoke("mpv hazır");
    }

    public void Load(string url)
    {
        var h = RequireHandle();
        lock (_seekLock)
            _pendingSeek = null;
        var err = MpvNative.CommandAsync(h, "loadfile", url, "replace");
        StatusChanged?.Invoke(err == 0 ? "yükleniyor..." : $"loadfile hata: {err}");
    }

    public void Stop()
    {
        var h = TryGetHandle();
        if (h == IntPtr.Zero) return;
        MpvNative.CommandAsync(h, "stop");
        StatusChanged?.Invoke("durduruldu");
    }

    /// <summary>Dosya yüklenince (FILE_LOADED) mutlak konuma sarar — resume için.</summary>
    public void SeekAfterLoad(double seconds)
    {
        lock (_seekLock)
            _pendingSeek = seconds;
    }

    public void SeekTo(double seconds)
    {
        var h = TryGetHandle();
        if (h == IntPtr.Zero) return;
        MpvNative.CommandAsync(h, "seek",
            Math.Max(0, seconds).ToString(CultureInfo.InvariantCulture), "absolute");
    }

    public void SeekRelative(double deltaSeconds)
    {
        var h = TryGetHandle();
        if (h == IntPtr.Zero) return;
        MpvNative.CommandAsync(h, "seek",
            deltaSeconds.ToString(CultureInfo.InvariantCulture), "relative");
    }

    public double Volume => Volatile.Read(ref _volume);

    public bool IsPaused => _paused;

    public bool IsMuted => _muted;

    public void SetVolume(double volume)
    {
        var h = TryGetHandle();
        if (h == IntPtr.Zero) return;
        var clamped = Math.Clamp(volume, 0, 100);
        Volatile.Write(ref _volume, clamped);
        MpvNative.SetPropertyString(h, "volume", clamped.ToString(CultureInfo.InvariantCulture));
    }

    public void SetMuted(bool muted)
    {
        var h = TryGetHandle();
        if (h == IntPtr.Zero) return;
        _muted = muted;
        MpvNative.SetPropertyString(h, "mute", muted ? "yes" : "no");
    }

    /// <summary>Bir dosya yüklenmiş/oynuyor mu? (tıkla-duraklat korumasında kullanılır)</summary>
    public bool HasFile => _hasFile;

    public void SetPaused(bool paused)
    {
        var h = RequireHandle();
        _paused = paused;
        MpvNative.SetPropertyString(h, "pause", paused ? "yes" : "no");
    }

    public void TogglePause() => SetPaused(!_paused);

    /// <summary>Stream isteği için User-Agent + HTTP header'ları (loadfile'dan önce çağrılır).</summary>
    public void SetStreamHeaders(string? userAgent, IReadOnlyList<string>? httpHeaderFields)
    {
        var h = RequireHandle();
        if (!string.IsNullOrWhiteSpace(userAgent))
            MpvNative.SetPropertyString(h, "user-agent", userAgent);
        if (httpHeaderFields is { Count: > 0 })
            MpvNative.SetPropertyStringList(h, "http-header-fields", httpHeaderFields);
    }

    public string GetPropertyString(string name)
    {
        var h = RequireHandle();
        var ptr = MpvNative.GetPropertyString(h, name);
        try { return MpvNative.PtrToUtf8(ptr) ?? string.Empty; }
        finally { MpvNative.Free(ptr); }
    }

    public double GetTimePosition()
    {
        var s = GetPropertyString("time-pos");
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    private void EventLoop()
    {
        while (_running)
        {
            var eventPtr = MpvNative.WaitEvent(_handle, 0.25);
            if (eventPtr == IntPtr.Zero)
                continue;

            var ev = Marshal.PtrToStructure<MpvNative.MpvEvent>(eventPtr);
            switch (ev.EventId)
            {
                case MpvNative.EventPropertyChange:
                    HandlePropertyChange(ev.Data);
                    break;
                case MpvNative.EventFileLoaded:
                    _hasFile = true;
                    PostStatus("dosya yüklendi");
                    double? target;
                    lock (_seekLock)
                    {
                        target = _pendingSeek;
                        _pendingSeek = null;
                    }
                    if (target is { } seekPos)
                    {
                        MpvNative.CommandAsync(_handle, "seek",
                            seekPos.ToString(CultureInfo.InvariantCulture), "absolute");
                    }
                    break;
                case MpvNative.EventEndFile:
                    _hasFile = false;
                    PostStatus("dosya bitti");
                    break;
                case MpvNative.EventShutdown:
                    return;
            }
        }
    }

    private void HandlePropertyChange(IntPtr data)
    {
        if (data == IntPtr.Zero)
            return;

        var prop = Marshal.PtrToStructure<MpvNative.MpvEventProperty>(data);
        var name = MpvNative.PtrToUtf8(prop.Name);
        switch (name)
        {
            case "time-pos" when prop.Format == MpvNative.FormatDouble && prop.Data != IntPtr.Zero:
                var seconds = Marshal.PtrToStructure<double>(prop.Data);
                // Resume kaydı burada throttle edilir (her olayda diske yazma yok).
                DispatcherInvoke(() => TimePositionChanged?.Invoke(seconds));
                break;
            case "duration" when prop.Format == MpvNative.FormatDouble && prop.Data != IntPtr.Zero:
                var duration = Marshal.PtrToStructure<double>(prop.Data);
                DispatcherInvoke(() => DurationChanged?.Invoke(duration));
                break;
            case "pause" when prop.Format == MpvNative.FormatFlag && prop.Data != IntPtr.Zero:
                _paused = Marshal.ReadInt32(prop.Data) != 0;
                // Dosya yokken gelen ilk pause=false olayı durumu kirletmesin.
                if (_hasFile)
                {
                    var paused = _paused;
                    DispatcherInvoke(() => PausedChanged?.Invoke(paused));
                    PostStatus(paused ? "duraklatıldı" : "oynatılıyor");
                }
                break;
            case "volume" when prop.Format == MpvNative.FormatDouble && prop.Data != IntPtr.Zero:
                var volume = Marshal.PtrToStructure<double>(prop.Data);
                Volatile.Write(ref _volume, volume);
                DispatcherInvoke(() => VolumeChanged?.Invoke(volume));
                break;
            case "mute" when prop.Format == MpvNative.FormatFlag && prop.Data != IntPtr.Zero:
                _muted = Marshal.ReadInt32(prop.Data) != 0;
                var muted = _muted;
                DispatcherInvoke(() => MutedChanged?.Invoke(muted));
                break;
        }
    }

    private void PostStatus(string text) => DispatcherInvoke(() => StatusChanged?.Invoke(text));

    private static void DispatcherInvoke(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
            return;
        if (dispatcher.CheckAccess())
            action();
        else
            dispatcher.InvokeAsync(action);
    }

    private void SetOption(string name, string value)
    {
        var err = MpvNative.SetOptionString(_handle, name, value);
        if (err < 0)
            StatusChanged?.Invoke($"option {name} reddedildi ({err})");
    }

    private IntPtr TryGetHandle()
    {
        lock (_lifecycleLock)
            return _disposed ? IntPtr.Zero : _handle;
    }

    private IntPtr RequireHandle()
    {
        var h = TryGetHandle();
        if (h == IntPtr.Zero)
            throw new InvalidOperationException("MpvController başlatılmadı (Initialize çağrılmadı).");
        return h;
    }

    public void Dispose()
    {
        Thread? threadToJoin;
        IntPtr handleToWake;
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _running = false;
            handleToWake = _handle;
            threadToJoin = _eventThread;
            _eventThread = null;
        }

        // Sıra: önce event thread'i durdur (yoksa WaitEvent, destroy edilmiş
        // handle'a erişir), sonra context'i yok et.
        if (handleToWake != IntPtr.Zero)
            MpvNative.WakeUp(handleToWake);

        var joined = threadToJoin is null || threadToJoin.Join(TimeSpan.FromSeconds(5));
        if (!joined)
            return;

        IntPtr handleToDestroy;
        lock (_lifecycleLock)
        {
            handleToDestroy = _handle;
            _handle = IntPtr.Zero;
        }

        if (handleToDestroy != IntPtr.Zero)
            MpvNative.TerminateDestroy(handleToDestroy);
    }
}
