using System;
using System.Runtime.InteropServices;

namespace MedalClone
{
    /// <summary>
    /// Pure-WinRT COM wrapper around Windows.Graphics.Capture (WGC).
    /// Zero external dependencies or WinMD references required.
    /// Captures DX12 / Borderless / MPO / BattlEye windows cleanly by forcing DWM delivery.
    /// </summary>
    internal sealed class WgcCaptureSession : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct SizeInt32
        {
            public int Width;
            public int Height;
        }

        // WinRT / D3D11 interop imports
        [DllImport("combase.dll", ExactSpelling = true)]
        private static extern int RoInitialize(int initType);

        [DllImport("combase.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern int WindowsCreateString(string sourceString, int length, out IntPtr hstring);

        [DllImport("combase.dll", ExactSpelling = true)]
        private static extern int WindowsDeleteString(IntPtr hstring);

        [DllImport("combase.dll", ExactSpelling = true)]
        private static extern int RoGetActivationFactory(IntPtr activatableClassId, [In] ref Guid iid, out IntPtr factory);

        [DllImport("d3d11.dll", ExactSpelling = true)]
        private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

        // Verified IIDs
        private static Guid IID_IDXGIDevice = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
        private static Guid IID_IGraphicsCaptureItemInterop = new Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
        private static Guid IID_IGraphicsCaptureItem = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
        private static Guid IID_IDirect3D11CaptureFramePoolStatics2 = new Guid("589B103F-6BBC-5DF5-A991-02E28B3B66D5");
        private static Guid IID_IDirect3D11CaptureFramePool = new Guid("24EB6D22-1975-422E-82E7-780DBD8DDF24");
        private static Guid IID_IDirect3D11CaptureFrame = new Guid("FA50C623-38DA-4B32-ACF3-FA9734AD800E");
        private static Guid IID_IDirect3DDxgiInterfaceAccess = new Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
        private static Guid IID_IGraphicsCaptureSession = new Guid("814E42A9-F70F-4AD7-939B-FDDCC6EB880D");
        private static Guid IID_IGraphicsCaptureSession2 = new Guid("2C39AE40-7D2E-5044-804E-8B6799D4CF9E");
        private static Guid IID_IGraphicsCaptureSession3 = new Guid("F2CDD966-22AE-5EA1-9596-3A289344C3BE");
        private static Guid IID_IClosable = new Guid("30D5A829-7FA4-4026-83BB-D75BAE4EA99E");

        private const int PixelFormatB8G8R8A8UIntNormalized = 87;
        private const int FramePoolBuffers = 2;

        // Vtable delegates
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CreateForTargetDelegate(IntPtr pThis, IntPtr handle, [In] ref Guid iid, out IntPtr result);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetSizeDelegate(IntPtr pThis, out SizeInt32 size);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CreateFreeThreadedDelegate(
            IntPtr pThis, IntPtr device, int pixelFormat, int numberOfBuffers, SizeInt32 size, out IntPtr result);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int RecreatePoolDelegate(
            IntPtr pThis, IntPtr device, int pixelFormat, int numberOfBuffers, SizeInt32 size);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int TryGetNextFrameDelegate(IntPtr pThis, out IntPtr frame);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CreateCaptureSessionDelegate(IntPtr pThis, IntPtr item, out IntPtr session);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetSurfaceDelegate(IntPtr pThis, out IntPtr surface);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetInterfaceDelegate(IntPtr pThis, [In] ref Guid iid, out IntPtr obj);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int StartCaptureDelegate(IntPtr pThis);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int PutBoolDelegate(IntPtr pThis, byte value);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CloseDelegate(IntPtr pThis);

        private IntPtr _pWinrtDevice;
        private IntPtr _pItem;
        private IntPtr _pFramePool;
        private IntPtr _pSession;
        private bool _disposed;

        public IntPtr TargetHandle { get; private set; }
        public bool IsWindowTarget { get; private set; }
        public int PoolWidth { get; private set; }
        public int PoolHeight { get; private set; }
        public int LastHr { get; private set; }
        public bool IsActive { get { return !_disposed && _pSession != IntPtr.Zero && _pFramePool != IntPtr.Zero; } }

        private static T GetVtbl<T>(IntPtr pObj, int slot) where T : class
        {
            IntPtr vtbl = Marshal.ReadIntPtr(pObj);
            IntPtr fn = Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
            return Marshal.GetDelegateForFunctionPointer(fn, typeof(T)) as T;
        }

        private static int GetActivationFactory(string className, ref Guid iid, out IntPtr pFactory)
        {
            pFactory = IntPtr.Zero;
            IntPtr hStr = IntPtr.Zero;
            int hr = WindowsCreateString(className, className.Length, out hStr);
            if (hr != 0) return hr;
            try
            {
                return RoGetActivationFactory(hStr, ref iid, out pFactory);
            }
            finally
            {
                if (hStr != IntPtr.Zero) WindowsDeleteString(hStr);
            }
        }

        private static void CloseAndRelease(ref IntPtr pObj)
        {
            if (pObj == IntPtr.Zero) return;
            try
            {
                IntPtr pClosable;
                if (Marshal.QueryInterface(pObj, ref IID_IClosable, out pClosable) == 0 && pClosable != IntPtr.Zero)
                {
                    try
                    {
                        var close = GetVtbl<CloseDelegate>(pClosable, 6);
                        close(pClosable);
                    }
                    finally
                    {
                        Marshal.Release(pClosable);
                    }
                }
            }
            catch { }
            try { Marshal.Release(pObj); } catch { }
            pObj = IntPtr.Zero;
        }

        public bool TryStart(IntPtr pD3D11Device, IntPtr targetHandle, bool isWindow, bool captureCursor)
        {
            Dispose();
            _disposed = false;
            TargetHandle = targetHandle;
            IsWindowTarget = isWindow;
            LastHr = 0;

            if (pD3D11Device == IntPtr.Zero || targetHandle == IntPtr.Zero)
            {
                LastHr = unchecked((int)0x80070057); // E_INVALIDARG
                return false;
            }

            try
            {
                // RO_INIT_MULTITHREADED = 1 (ignore RPC_E_CHANGED_MODE if thread is already STA)
                int roHr = RoInitialize(1);
                if (roHr < 0 && roHr != unchecked((int)0x80010106))
                {
                    LastHr = roHr;
                    return false;
                }

                // 1. Wrap D3D11 device as WinRT IDirect3DDevice
                IntPtr pDxgiDev;
                int hr = Marshal.QueryInterface(pD3D11Device, ref IID_IDXGIDevice, out pDxgiDev);
                if (hr != 0 || pDxgiDev == IntPtr.Zero)
                {
                    LastHr = hr;
                    return false;
                }
                try
                {
                    hr = CreateDirect3D11DeviceFromDXGIDevice(pDxgiDev, out _pWinrtDevice);
                }
                finally
                {
                    Marshal.Release(pDxgiDev);
                }
                if (hr != 0 || _pWinrtDevice == IntPtr.Zero)
                {
                    LastHr = hr;
                    Dispose();
                    return false;
                }

                // 2. Create IGraphicsCaptureItem for HWND or HMONITOR
                IntPtr pItemInterop;
                hr = GetActivationFactory("Windows.Graphics.Capture.GraphicsCaptureItem", ref IID_IGraphicsCaptureItemInterop, out pItemInterop);
                if (hr != 0 || pItemInterop == IntPtr.Zero)
                {
                    LastHr = hr;
                    Dispose();
                    return false;
                }
                try
                {
                    int slot = isWindow ? 3 : 4; // 3 = CreateForWindow, 4 = CreateForMonitor
                    var createForTarget = GetVtbl<CreateForTargetDelegate>(pItemInterop, slot);
                    hr = createForTarget(pItemInterop, targetHandle, ref IID_IGraphicsCaptureItem, out _pItem);
                }
                finally
                {
                    Marshal.Release(pItemInterop);
                }
                if (hr != 0 || _pItem == IntPtr.Zero)
                {
                    LastHr = hr;
                    Dispose();
                    return false;
                }

                // Read initial item size
                var getItemSize = GetVtbl<GetSizeDelegate>(_pItem, 7);
                SizeInt32 itemSize;
                hr = getItemSize(_pItem, out itemSize);
                if (hr != 0 || itemSize.Width <= 0 || itemSize.Height <= 0)
                {
                    LastHr = hr != 0 ? hr : unchecked((int)0x80004005);
                    Dispose();
                    return false;
                }
                PoolWidth = itemSize.Width;
                PoolHeight = itemSize.Height;

                // 3. Create free-threaded Direct3D11CaptureFramePool (no DispatcherQueue needed)
                IntPtr pPoolStatics2;
                hr = GetActivationFactory("Windows.Graphics.Capture.Direct3D11CaptureFramePool", ref IID_IDirect3D11CaptureFramePoolStatics2, out pPoolStatics2);
                if (hr != 0 || pPoolStatics2 == IntPtr.Zero)
                {
                    LastHr = hr;
                    Dispose();
                    return false;
                }
                try
                {
                    var createFreeThreaded = GetVtbl<CreateFreeThreadedDelegate>(pPoolStatics2, 6);
                    hr = createFreeThreaded(pPoolStatics2, _pWinrtDevice, PixelFormatB8G8R8A8UIntNormalized, FramePoolBuffers, itemSize, out _pFramePool);
                }
                finally
                {
                    Marshal.Release(pPoolStatics2);
                }
                if (hr != 0 || _pFramePool == IntPtr.Zero)
                {
                    LastHr = hr;
                    Dispose();
                    return false;
                }

                // 4. Create capture session from pool + item
                var createSession = GetVtbl<CreateCaptureSessionDelegate>(_pFramePool, 10);
                hr = createSession(_pFramePool, _pItem, out _pSession);
                if (hr != 0 || _pSession == IntPtr.Zero)
                {
                    LastHr = hr;
                    Dispose();
                    return false;
                }

                // 5. Optional Win10 2004+ cursor toggle & Win11 20348+ yellow border removal
                SetCursorEnabled(captureCursor);
                TryDisableBorder();

                // 6. Start capture
                var startCapture = GetVtbl<StartCaptureDelegate>(_pSession, 6);
                hr = startCapture(_pSession);
                if (hr != 0)
                {
                    LastHr = hr;
                    Dispose();
                    return false;
                }

                LastHr = 0;
                return true;
            }
            catch (Exception ex)
            {
                LastHr = Marshal.GetHRForException(ex);
                Dispose();
                return false;
            }
        }

        public void SetCursorEnabled(bool enabled)
        {
            if (_pSession == IntPtr.Zero) return;
            try
            {
                IntPtr pSession2;
                if (Marshal.QueryInterface(_pSession, ref IID_IGraphicsCaptureSession2, out pSession2) == 0 && pSession2 != IntPtr.Zero)
                {
                    try
                    {
                        var putCursor = GetVtbl<PutBoolDelegate>(pSession2, 7);
                        putCursor(pSession2, enabled ? (byte)1 : (byte)0);
                    }
                    finally
                    {
                        Marshal.Release(pSession2);
                    }
                }
            }
            catch { }
        }

        private void TryDisableBorder()
        {
            if (_pSession == IntPtr.Zero) return;
            try
            {
                IntPtr pSession3;
                if (Marshal.QueryInterface(_pSession, ref IID_IGraphicsCaptureSession3, out pSession3) == 0 && pSession3 != IntPtr.Zero)
                {
                    try
                    {
                        var putBorder = GetVtbl<PutBoolDelegate>(pSession3, 7);
                        putBorder(pSession3, 0);
                    }
                    finally
                    {
                        Marshal.Release(pSession3);
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// Drains pending frames and passes the newest ID3D11Texture2D* to onTexture(pTex, contentW, contentH).
        /// Returns true if a new frame was delivered.
        /// </summary>
        public bool TryAcquireLatestFrame(Action<IntPtr, int, int> onTexture)
        {
            if (!IsActive) return false;

            var tryGetNext = GetVtbl<TryGetNextFrameDelegate>(_pFramePool, 7);
            IntPtr pLatestFrame = IntPtr.Zero;

            try
            {
                while (true)
                {
                    IntPtr pNext = IntPtr.Zero;
                    int hr = tryGetNext(_pFramePool, out pNext);
                    if (hr != 0)
                    {
                        LastHr = hr;
                        break;
                    }
                    if (pNext == IntPtr.Zero)
                        break;

                    if (pLatestFrame != IntPtr.Zero)
                        CloseAndRelease(ref pLatestFrame);
                    pLatestFrame = pNext;
                }

                if (pLatestFrame == IntPtr.Zero)
                    return false;

                var getContentSize = GetVtbl<GetSizeDelegate>(pLatestFrame, 8);
                SizeInt32 contentSize;
                int sizeHr = getContentSize(pLatestFrame, out contentSize);

                var getSurface = GetVtbl<GetSurfaceDelegate>(pLatestFrame, 6);
                IntPtr pSurface;
                int surfHr = getSurface(pLatestFrame, out pSurface);
                if (surfHr == 0 && pSurface != IntPtr.Zero)
                {
                    try
                    {
                        IntPtr pAccess;
                        if (Marshal.QueryInterface(pSurface, ref IID_IDirect3DDxgiInterfaceAccess, out pAccess) == 0 && pAccess != IntPtr.Zero)
                        {
                            try
                            {
                                var getInterface = GetVtbl<GetInterfaceDelegate>(pAccess, 3);
                                IntPtr pTex;
                                if (getInterface(pAccess, ref NativeInterop.IID_ID3D11Texture2D, out pTex) == 0 && pTex != IntPtr.Zero)
                                {
                                    try
                                    {
                                        int cw = (sizeHr == 0 && contentSize.Width > 0) ? contentSize.Width : PoolWidth;
                                        int ch = (sizeHr == 0 && contentSize.Height > 0) ? contentSize.Height : PoolHeight;
                                        onTexture(pTex, cw, ch);
                                    }
                                    finally
                                    {
                                        Marshal.Release(pTex);
                                    }
                                }
                            }
                            finally
                            {
                                Marshal.Release(pAccess);
                            }
                        }
                    }
                    finally
                    {
                        Marshal.Release(pSurface);
                    }
                }

                if (sizeHr == 0 && contentSize.Width > 0 && contentSize.Height > 0 &&
                    (contentSize.Width != PoolWidth || contentSize.Height != PoolHeight))
                {
                    var recreate = GetVtbl<RecreatePoolDelegate>(_pFramePool, 6);
                    int recHr = recreate(_pFramePool, _pWinrtDevice, PixelFormatB8G8R8A8UIntNormalized, FramePoolBuffers, contentSize);
                    if (recHr == 0)
                    {
                        PoolWidth = contentSize.Width;
                        PoolHeight = contentSize.Height;
                    }
                    else
                    {
                        LastHr = recHr;
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                LastHr = Marshal.GetHRForException(ex);
                return false;
            }
            finally
            {
                if (pLatestFrame != IntPtr.Zero)
                    CloseAndRelease(ref pLatestFrame);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            CloseAndRelease(ref _pSession);
            CloseAndRelease(ref _pFramePool);
            if (_pItem != IntPtr.Zero) { try { Marshal.Release(_pItem); } catch { } _pItem = IntPtr.Zero; }
            if (_pWinrtDevice != IntPtr.Zero) { try { Marshal.Release(_pWinrtDevice); } catch { } _pWinrtDevice = IntPtr.Zero; }
            TargetHandle = IntPtr.Zero;
        }
    }
}
