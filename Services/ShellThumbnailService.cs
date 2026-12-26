using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace FluentUSB.Services;

/// <summary>
/// 通过 Windows Shell（IShellItemImageFactory）提取文件缩略图。
/// 独立 STA 后台线程按队列串行提取（带消息泵、后台线程优先级），结果回到 UI 线程生成位图并回调；
/// 没有缩略图（文件夹、程序、无处理器的格式）或提取失败时回调 null，由调用方回退到图标。
/// 只缓存成功结果，失败可重试。
/// </summary>
internal sealed class ShellThumbnailService : IDisposable
{
    private const int ThumbnailSize = 64;
    private const int MaxCacheEntries = 512;
    private const int MaxQueueLength = 256;

    private const int SiigbfThumbnailOnly = 0x8;
    private const uint CoinitApartmentThreaded = 0x2;
    private const int ThreadModeBackgroundBegin = 0x00010000;
    private const uint QsAllInput = 0x04FF;
    private const uint PmRemove = 0x0001;
    private const uint WaitFailed = 0xFFFFFFFF;

    private static readonly Guid IidShellItemImageFactory = new("bcc18b79-ba16-442f-80c4-8a59c30c463b");

    private readonly object _gate = new();
    private readonly Queue<WorkItem> _queue = new();
    private readonly Dictionary<string, List<Action<Bitmap?>>> _waiters = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Bitmap> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _cacheOrder = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly IntPtr[] _waitHandles;

    private Thread? _worker;
    private string? _activeKey;
    private bool _disposed;

    public ShellThumbnailService()
    {
        _waitHandles = [_wake.SafeWaitHandle.DangerousGetHandle()];
    }

    /// <summary>请求一个文件的缩略图；回调在 UI 线程触发，结果为 null 表示没有可用缩略图。</summary>
    public void Request(string path, long modifiedTicks, long fileSize, Action<Bitmap?> callback)
    {
        if (string.IsNullOrEmpty(path))
        {
            Dispatcher.UIThread.Post(() => callback(null));
            return;
        }

        var key = MakeKey(path, modifiedTicks, fileSize);
        List<Action<Bitmap?>>? droppedWaiters = null;

        lock (_gate)
        {
            if (_disposed)
                return;

            if (_cache.TryGetValue(key, out var cached))
            {
                Dispatcher.UIThread.Post(() => callback(cached));
                return;
            }

            if (_waiters.TryGetValue(key, out var existing))
            {
                existing.Add(callback);
                return;
            }

            // 队列过长时丢弃最早排队的请求，让当前可见区域的新请求尽快得到处理
            while (_queue.Count >= MaxQueueLength)
            {
                var dropped = _queue.Dequeue();
                if (_waiters.Remove(dropped.Key, out var droppedList))
                {
                    droppedWaiters ??= [];
                    droppedWaiters.AddRange(droppedList);
                }
            }

            _waiters[key] = [callback];
            _queue.Enqueue(new WorkItem(key, path));
            EnsureWorker();
        }

        if (droppedWaiters is not null)
        {
            Dispatcher.UIThread.Post(() =>
            {
                foreach (var callback in droppedWaiters)
                    callback(null);
            });
        }

        try
        {
            _wake.Set();
        }
        catch (ObjectDisposedException)
        {
            // 服务已释放
        }
    }

    /// <summary>取消某个文件的待处理请求（行滚出视野或复用到其它文件时调用）。</summary>
    public void Cancel(string path, long modifiedTicks, long fileSize)
    {
        if (string.IsNullOrEmpty(path))
            return;

        var key = MakeKey(path, modifiedTicks, fileSize);
        lock (_gate)
        {
            _waiters.Remove(key);
        }
    }

    /// <summary>丢弃尚未完成的全部请求（切换目录或关闭缩略图时调用），正在提取的一项完成后不再分发。</summary>
    public void CancelPending()
    {
        lock (_gate)
        {
            if (_queue.Count == 0 && _activeKey is null)
                return;

            foreach (var item in _queue)
                _waiters.Remove(item.Key);
            _queue.Clear();

            if (_activeKey is not null)
                _waiters.Remove(_activeKey);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            _queue.Clear();
            _waiters.Clear();
            _cache.Clear();
            _cacheOrder.Clear();
            _activeKey = null;
            _worker = null;
        }

        try
        {
            _wake.Set();
        }
        catch (ObjectDisposedException)
        {
            // 已释放
        }

        try
        {
            _wake.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // 已释放
        }
    }

    private static string MakeKey(string path, long modifiedTicks, long fileSize) =>
        $"{path}|{modifiedTicks}|{fileSize}|{ThumbnailSize}";

    private void EnsureWorker()
    {
        if (_worker is not null)
            return;

        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "FluentUSB Thumbnails",
        };
        _worker.SetApartmentState(ApartmentState.STA);
        _worker.Start();
    }

    private void WorkerLoop()
    {
        CoInitializeEx(IntPtr.Zero, CoinitApartmentThreaded);

        // 后台模式：同时降低 CPU 与磁盘 I/O 优先级，避免批量提取缩略图时和界面抢资源
        SetThreadPriority(GetCurrentThread(), ThreadModeBackgroundBegin);

        // 先建立线程消息队列，MsgWaitForMultipleObjects 才能收到 COM/Shell 消息
        PeekMessageW(out _, IntPtr.Zero, 0, 0, 0);

        try
        {
            while (true)
            {
                WorkItem item = default;
                var hasItem = false;
                lock (_gate)
                {
                    if (_disposed)
                        return;

                    if (_queue.Count > 0)
                    {
                        item = _queue.Dequeue();
                        _activeKey = item.Key;
                        hasItem = true;
                    }
                }

                if (!hasItem)
                {
                    // STA 线程必须泵消息：部分 Shell 缩略图提供程序依赖消息循环，
                    // 不泵消息会导致提取偶发失败或长时间无响应
                    var wait = MsgWaitForMultipleObjects(1, _waitHandles, false, 1000, QsAllInput);
                    if (wait == 1)
                        PumpMessages();
                    else if (wait == WaitFailed)
                        Thread.Sleep(20);
                    continue;
                }

                bool wanted;
                lock (_gate)
                {
                    if (_disposed)
                        return;

                    wanted = _waiters.ContainsKey(item.Key);
                    if (!wanted)
                        _activeKey = null;
                }

                // 已取消的排队请求直接跳过，不触发 Shell 提取
                if (!wanted)
                    continue;

                var image = Extract(item.Path);

                List<Action<Bitmap?>>? waiters;
                lock (_gate)
                {
                    _activeKey = null;
                    if (_disposed)
                        return;

                    // 提取期间被取消：丢弃结果
                    if (!_waiters.Remove(item.Key, out waiters) || waiters is null)
                        continue;
                }

                PostThumbnail(item.Key, image, waiters);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"缩略图提取线程异常退出：{ex.Message}");
            lock (_gate)
            {
                _worker = null;
                _activeKey = null;
            }
        }
        finally
        {
            CoUninitialize();
        }
    }

    private void PostThumbnail(string key, ThumbnailPixels? image, List<Action<Bitmap?>> waiters)
    {
        // 位图在 UI 线程创建，避免跨线程触碰渲染资源；只缓存成功结果，失败交给调用方重试
        Dispatcher.UIThread.Post(() =>
        {
            Bitmap? bitmap = null;
            if (image is not null)
            {
                try
                {
                    bitmap = CreateBitmap(image);
                }
                catch (Exception)
                {
                    bitmap = null;
                }
            }

            if (bitmap is not null)
            {
                lock (_gate)
                {
                    if (!_disposed)
                        Cache(key, bitmap);
                }
            }

            foreach (var callback in waiters)
                callback(bitmap);
        });
    }

    /// <summary>调用方持有 <see cref="_gate"/>。</summary>
    private void Cache(string key, Bitmap bitmap)
    {
        if (_cache.ContainsKey(key))
            return;

        _cache[key] = bitmap;
        _cacheOrder.Enqueue(key);

        // 淘汰旧条目时只移出字典，不主动 Dispose：列表行可能仍绑定着旧缩略图，交给 GC 回收
        while (_cacheOrder.Count > MaxCacheEntries)
        {
            var oldest = _cacheOrder.Dequeue();
            _cache.Remove(oldest);
        }
    }

    private static ThumbnailPixels? Extract(string path)
    {
        IShellItemImageFactory? factory = null;
        var hBitmap = IntPtr.Zero;

        try
        {
            var iid = IidShellItemImageFactory;
            var hr = SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out factory);
            if (hr != 0 || factory is null)
                return null;

            // 只请求缩略图并让 Shell 缩放到目标尺寸：
            // 不加 SIIGBF_BIGGERSIZEOK，避免拿回缓存里的大尺寸位图导致解码/上传峰值
            var size = new NativeSize { cx = ThumbnailSize, cy = ThumbnailSize };
            var result = factory.GetImage(size, SiigbfThumbnailOnly, out hBitmap);
            if (result != 0 || hBitmap == IntPtr.Zero)
                return null;

            return DecodePixels(hBitmap);
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (hBitmap != IntPtr.Zero)
                DeleteObject(hBitmap);

            if (factory is not null)
            {
                try
                {
                    Marshal.FinalReleaseComObject(factory);
                }
                catch (Exception)
                {
                    // COM 释放失败不影响结果
                }
            }
        }
    }

    private static ThumbnailPixels? DecodePixels(IntPtr hBitmap)
    {
        if (GetObject(hBitmap, Marshal.SizeOf<BitmapHeader>(), out var header) == 0)
            return null;

        var width = header.bmWidth;
        var height = header.bmHeight;
        if (width <= 0 || height <= 0 || (long)width * height > 1024 * 1024)
            return null;

        var stride = width * 4;
        var pixels = new byte[stride * height];
        var info = new BitmapInfo
        {
            Header = new BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                Width = width,
                Height = -height, // 负高度表示自上而下的行序
                Planes = 1,
                BitCount = 32,
                Compression = 0, // BI_RGB
            },
        };

        var hdc = GetDC(IntPtr.Zero);
        try
        {
            if (GetDIBits(hdc, hBitmap, 0, (uint)height, pixels, ref info, 0) == 0)
                return null;
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, hdc);
        }

        // Shell 返回的 HBITMAP 可能完全没有 alpha 通道（全 0），按不透明处理，避免整张图变透明
        var hasAlpha = false;
        for (var i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] != 0)
            {
                hasAlpha = true;
                break;
            }
        }

        if (!hasAlpha)
        {
            for (var i = 3; i < pixels.Length; i += 4)
                pixels[i] = 255;
        }

        return new ThumbnailPixels(pixels, width, height);
    }

    private static Bitmap CreateBitmap(ThumbnailPixels image)
    {
        var bitmap = new WriteableBitmap(
            new PixelSize(image.Width, image.Height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Premul);

        using (var locked = bitmap.Lock())
        {
            var stride = image.Width * 4;
            if (locked.RowBytes == stride)
            {
                Marshal.Copy(image.Pixels, 0, locked.Address, image.Pixels.Length);
            }
            else
            {
                for (var y = 0; y < image.Height; y++)
                    Marshal.Copy(image.Pixels, y * stride, IntPtr.Add(locked.Address, y * locked.RowBytes), stride);
            }
        }

        return bitmap;
    }

    private static void PumpMessages()
    {
        while (PeekMessageW(out var msg, IntPtr.Zero, 0, 0, PmRemove))
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

    private readonly record struct WorkItem(string Key, string Path);

    private sealed record ThumbnailPixels(byte[] Pixels, int Width, int Height);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize
    {
        public int cx;
        public int cy;
    }

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(NativeSize size, int flags, out IntPtr phbm);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public uint Colors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        IntPtr pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? ppv);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetObjectW")]
    private static extern int GetObject(IntPtr h, int c, out BitmapHeader pv);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(
        IntPtr hdc,
        IntPtr hbm,
        uint start,
        uint cLines,
        [Out] byte[] lpvBits,
        ref BitmapInfo lpbmi,
        uint usage);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll")]
    private static extern bool SetThreadPriority(IntPtr hThread, int nPriority);

    [DllImport("user32.dll")]
    private static extern uint MsgWaitForMultipleObjects(
        uint nCount,
        IntPtr[] pHandles,
        bool bWaitAll,
        uint dwMilliseconds,
        uint dwWakeMask);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "PeekMessageW")]
    private static extern bool PeekMessageW(
        out NativeMessage lpMsg,
        IntPtr hWnd,
        uint wMsgFilterMin,
        uint wMsgFilterMax,
        uint wRemoveMsg);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref NativeMessage lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "DispatchMessageW")]
    private static extern IntPtr DispatchMessageW(ref NativeMessage lpMsg);
}
