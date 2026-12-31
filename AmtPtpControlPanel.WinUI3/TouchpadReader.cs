using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AmtPtpControlPanel.WinUI3
{
    /// <summary>
    /// One contact of a Precision Touchpad input report.
    /// </summary>
    public struct TouchContact
    {
        public int Id;

        /// <summary>True while the finger touches the surface, false while it hovers or lifts.</summary>
        public bool Tip;

        /// <summary>False when the driver rejects the contact (palm rejection).</summary>
        public bool Confidence;

        /// <summary>Position on the surface, 0..1 from the left / top edge.</summary>
        public double X;
        public double Y;

        /// <summary>Axes of the contact ellipse in mm, 0 when the device does not report them.</summary>
        public double MajorMm;
        public double MinorMm;

        /// <summary>Clockwise rotation of the major axis from vertical, in degrees.</summary>
        public double AngleDeg;

        /// <summary>Pressure (0..255 on the Magic Trackpad 2), -1 when not reported.</summary>
        public int Pressure;

        /// <summary>The trackpad's own guess of the finger type (6 = palm), -1 when not reported.</summary>
        public int FingerType;

        public bool IsPalm => !Confidence || FingerType == 6;
    }

    /// <summary>
    /// All the contacts of one touchpad frame.
    /// </summary>
    public sealed class TouchFrame
    {
        public double SurfaceWidthMm;
        public double SurfaceHeightMm;
        public bool ButtonDown;
        public List<TouchContact> Contacts = new List<TouchContact>();
    }

    /// <summary>
    /// Reads Precision Touchpad reports through Raw Input and decodes them with the HID
    /// parser, so it follows the report descriptor and needs no access to the drivers.
    /// Raw Input is delivered to the given window, which is subclassed while reading.
    /// </summary>
    public sealed partial class TouchpadReader : IDisposable
    {
        /// <summary>
        /// Raised when a complete touchpad frame has been decoded.
        /// The <see cref="TouchFrame"/> instance and its <see cref="TouchFrame.Contacts"/> list
        /// are reused across frames for each device, so subscribers must consume the frame
        /// synchronously without retaining references to it.
        /// </summary>
        public event Action<TouchFrame>? FrameReceived;
        public event Action<bool>? ConnectionChanged;
        public event Action<string>? ErrorOccurred;

        private const uint WM_NCDESTROY = 0x0082;
        private const uint WM_INPUT_DEVICE_CHANGE = 0x00FE;
        private const uint WM_INPUT = 0x00FF;
        private const uint GIDC_ARRIVAL = 1;
        private const uint GIDC_REMOVAL = 2;
        private const uint RID_INPUT = 0x10000003;
        private const uint RIM_TYPEHID = 2;
        private const uint RIDI_PREPARSEDDATA = 0x20000005;
        private const uint RIDEV_REMOVE = 0x00000001;
        private const uint RIDEV_INPUTSINK = 0x00000100;
        private const uint RIDEV_DEVNOTIFY = 0x00002000;
        private const int HIDP_STATUS_SUCCESS = 0x00110000;
        private const int HidP_Input = 0;

        private const ushort PageGenericDesktop = 0x01;
        private const ushort PageDigitizer = 0x0D;
        private const ushort PageButton = 0x09;
        private const ushort PageVendor = 0xFF00;

        private const ushort UsageX = 0x30;
        private const ushort UsageY = 0x31;
        private const ushort UsageTouchPad = 0x05;
        private const ushort UsagePressure = 0x30;
        private const ushort UsageTipSwitch = 0x42;
        private const ushort UsageConfidence = 0x47;
        private const ushort UsageWidth = 0x48;
        private const ushort UsageContactId = 0x51;
        private const ushort UsageContactCount = 0x54;

        // Vendor usages added to each finger collection by the Magic Trackpad 2 drivers.
        private const ushort VendorTouchMajor = 0x03;
        private const ushort VendorTouchMinor = 0x04;
        private const ushort VendorOrientation = 0x05;
        private const ushort VendorFingerType = 0x06;

        private const long ErrorThrottleMs = 2000;

        private static readonly UIntPtr SubclassId = (UIntPtr)0x4D543250; // "MT2P"
        private static readonly uint RawInputHeaderSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
        private static readonly int RawInputHeaderTypeOffset = (int)Marshal.OffsetOf<RAWINPUTHEADER>(nameof(RAWINPUTHEADER.dwType));
        private static readonly int RawInputHeaderDeviceOffset = (int)Marshal.OffsetOf<RAWINPUTHEADER>(nameof(RAWINPUTHEADER.hDevice));

        private readonly Dictionary<IntPtr, DeviceInfo?> _devices = new Dictionary<IntPtr, DeviceInfo?>();
        private readonly object _subclassLock = new object();
        private readonly Dictionary<IntPtr, GCHandle> _subclassHandles = new Dictionary<IntPtr, GCHandle>();
        private readonly IWindowSubclassApi? _interop;
        private IntPtr _hwnd;
        private bool _disposed;
        private IntPtr _buffer;
        private int _bufferSize;
        private long _lastErrorReportTick = long.MinValue;
        private int _runtimeErrorCount;

        public TouchpadReader()
        {
        }

        internal TouchpadReader(IWindowSubclassApi interop)
        {
            _interop = interop ?? throw new ArgumentNullException(nameof(interop));
        }

        public bool IsRunning => _hwnd != IntPtr.Zero;
        public bool HasConnectedTouchpad { get; private set; }
        public int LastErrorCode { get; private set; }
        public string? LastErrorMessage { get; private set; }
        public int RuntimeErrorCount => _runtimeErrorCount;

        internal int ActiveSubclassHandleCount
        {
            get
            {
                lock (_subclassLock)
                    return _subclassHandles.Count;
            }
        }

        internal bool HasActiveSubclassHandle(IntPtr hwnd)
        {
            lock (_subclassLock)
                return _subclassHandles.TryGetValue(hwnd, out GCHandle handle) && handle.IsAllocated;
        }

        public bool Start(IntPtr hwnd)
        {
            if (_disposed)
                return false;

            if (IsRunning)
                return true;

            LastErrorCode = 0;
            LastErrorMessage = null;
            _lastErrorReportTick = long.MinValue;
            _runtimeErrorCount = 0;

            GCHandle handle;
            bool reused;
            lock (_subclassLock)
            {
                if (_subclassHandles.TryGetValue(hwnd, out handle))
                {
                    reused = true;
                }
                else
                {
                    handle = GCHandle.Alloc(this);
                    _subclassHandles[hwnd] = handle;
                    reused = false;
                }
            }

            bool subclassed;
            unsafe
            {
                subclassed = InvokeSetWindowSubclass(hwnd, &SubclassWndProc, SubclassId, unchecked((nuint)GCHandle.ToIntPtr(handle)));
            }

            if (!subclassed)
            {
                LastErrorCode = Marshal.GetLastWin32Error();
                LastErrorMessage = FormatWin32Error(LastErrorCode);
                if (!reused)
                    ReleaseSubclassHandle(hwnd, handle);
                return false;
            }

            if (!InvokeRegisterRawInputDevices(hwnd, RIDEV_INPUTSINK | RIDEV_DEVNOTIFY))
            {
                LastErrorCode = Marshal.GetLastWin32Error();
                LastErrorMessage = FormatWin32Error(LastErrorCode);
                // Keep the handle valid if RemoveWindowSubclass fails; WM_NCDESTROY or a later removal will free it.
                TryRemoveWindowSubclass(hwnd);
                return false;
            }

            lock (_subclassLock)
            {
                if (!_subclassHandles.ContainsKey(hwnd))
                    return false;

                _hwnd = hwnd;
            }

            if (_interop == null)
                RefreshConnectedDevices();
            return true;
        }

        public void Stop()
        {
            IntPtr hwnd = _hwnd;
            if (hwnd == IntPtr.Zero)
                return;

            InvokeRegisterRawInputDevices(IntPtr.Zero, RIDEV_REMOVE);

            _hwnd = IntPtr.Zero;
            ClearDevices();
            HasConnectedTouchpad = false;

            // Keep the handle valid if RemoveWindowSubclass fails; WM_NCDESTROY or a later removal will free it.
            TryRemoveWindowSubclass(hwnd);
        }

        public void Dispose()
        {
            _disposed = true;
            Stop();
            // Retry removal for any windows whose earlier RemoveWindowSubclass failed.
            // Handles whose removal still fails remain allocated until WM_NCDESTROY.
            IntPtr[] remainingHwnds;
            lock (_subclassLock)
            {
                remainingHwnds = _subclassHandles.Count > 0
                    ? new List<IntPtr>(_subclassHandles.Keys).ToArray()
                    : Array.Empty<IntPtr>();
            }

            foreach (IntPtr hwnd in remainingHwnds)
                TryRemoveWindowSubclass(hwnd);

            ClearDevices();

            if (_buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_buffer);
                _buffer = IntPtr.Zero;
                _bufferSize = 0;
            }
        }

        private bool IsActiveWindow(IntPtr hwnd) => !_disposed && _hwnd == hwnd && hwnd != IntPtr.Zero;

        private unsafe bool InvokeSetWindowSubclass(IntPtr hwnd, delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, UIntPtr, UIntPtr, IntPtr> pfnSubclass, UIntPtr uIdSubclass, UIntPtr dwRefData)
        {
            return _interop != null
                ? _interop.SetWindowSubclass(hwnd, pfnSubclass, uIdSubclass, dwRefData)
                : SetWindowSubclass(hwnd, pfnSubclass, uIdSubclass, dwRefData);
        }

        private unsafe bool InvokeRemoveWindowSubclass(IntPtr hwnd, delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, UIntPtr, UIntPtr, IntPtr> pfnSubclass, UIntPtr uIdSubclass)
        {
            return _interop != null
                ? _interop.RemoveWindowSubclass(hwnd, pfnSubclass, uIdSubclass)
                : RemoveWindowSubclass(hwnd, pfnSubclass, uIdSubclass);
        }

        private bool InvokeRegisterRawInputDevices(IntPtr hwndTarget, uint dwFlags)
        {
            if (_interop != null)
                return _interop.RegisterRawInputDevices(hwndTarget, dwFlags);

            RAWINPUTDEVICE[] rid =
            {
                new RAWINPUTDEVICE
                {
                    usUsagePage = PageDigitizer,
                    usUsage = UsageTouchPad,
                    dwFlags = dwFlags,
                    hwndTarget = hwndTarget,
                },
            };

            return RegisterRawInputDevices(rid, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
        }

        private bool TryRemoveWindowSubclass(IntPtr hwnd)
        {
            bool removed;
            unsafe
            {
                removed = InvokeRemoveWindowSubclass(hwnd, &SubclassWndProc, SubclassId);
            }

            if (removed)
                ReleaseSubclassHandle(hwnd);

            return removed;
        }

        private void ReleaseSubclassHandle(IntPtr hwnd, GCHandle? expectedHandle = null)
        {
            GCHandle handleToFree = default;
            lock (_subclassLock)
            {
                if (_subclassHandles.TryGetValue(hwnd, out GCHandle existing) &&
                    (expectedHandle == null || GCHandle.ToIntPtr(existing) == GCHandle.ToIntPtr(expectedHandle.Value)))
                {
                    _subclassHandles.Remove(hwnd);
                    handleToFree = existing;
                }
            }

            if (handleToFree.IsAllocated)
                handleToFree.Free();
        }

        private void HandleWindowDestroyed(IntPtr hwnd, UIntPtr uIdSubclass, GCHandle handle)
        {
            if (_hwnd == hwnd)
            {
                _hwnd = IntPtr.Zero;
                ClearDevices();
                HasConnectedTouchpad = false;
            }

            unsafe
            {
                InvokeRemoveWindowSubclass(hwnd, &SubclassWndProc, uIdSubclass);
            }

            ReleaseSubclassHandle(hwnd, handle);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
        private static IntPtr SubclassWndProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData)
        {
            IWindowSubclassApi? interop = null;

            if (dwRefData != UIntPtr.Zero && (uMsg == WM_INPUT || uMsg == WM_INPUT_DEVICE_CHANGE || uMsg == WM_NCDESTROY))
            {
                TouchpadReader? activeReader = null;
                try
                {
                    GCHandle handle = GCHandle.FromIntPtr(unchecked((nint)dwRefData));
                    if (handle.Target is TouchpadReader reader)
                    {
                        activeReader = reader;
                        interop = reader._interop;

                        if (uMsg == WM_INPUT)
                        {
                            if (reader.IsActiveWindow(hWnd))
                                reader.HandleRawInput(lParam);
                        }
                        else if (uMsg == WM_INPUT_DEVICE_CHANGE)
                        {
                            if (reader.IsActiveWindow(hWnd))
                                reader.HandleDeviceChange((uint)wParam, lParam);
                        }
                        else if (uMsg == WM_NCDESTROY)
                        {
                            reader.HandleWindowDestroyed(hWnd, uIdSubclass, handle);
                        }
                    }
                }
                catch (Exception ex)
                {
                    // Never let a malformed report or teardown error take down the window procedure.
                    if (uMsg != WM_NCDESTROY && activeReader != null && activeReader.IsActiveWindow(hWnd))
                    {
                        try
                        {
                            activeReader.ReportRuntimeError(ex);
                        }
                        catch
                        {
                            // Never let an error subscriber escape an UnmanagedCallersOnly callback.
                        }
                    }
                }
            }

            // WM_INPUT must still reach DefWindowProc so the system can clean up.
            return interop != null
                ? interop.DefSubclassProc(hWnd, uMsg, wParam, lParam)
                : DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        internal unsafe interface IWindowSubclassApi
        {
            bool SetWindowSubclass(IntPtr hWnd, delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, UIntPtr, UIntPtr, IntPtr> pfnSubclass, UIntPtr uIdSubclass, UIntPtr dwRefData);
            bool RemoveWindowSubclass(IntPtr hWnd, delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, UIntPtr, UIntPtr, IntPtr> pfnSubclass, UIntPtr uIdSubclass);
            IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);
            bool RegisterRawInputDevices(IntPtr hwndTarget, uint dwFlags);
        }

        private void HandleDeviceChange(uint changeType, IntPtr hDevice)
        {
            if (changeType == GIDC_REMOVAL)
            {
                EvictDevice(hDevice);
                UpdateConnectionState(notify: true);
            }
            else if (changeType == GIDC_ARRIVAL)
            {
                EvictDevice(hDevice);
                GetDevice(hDevice);
                UpdateConnectionState(notify: true);
            }
        }

        private void HandleRawInput(IntPtr hRawInput)
        {
            if (_buffer == IntPtr.Zero)
            {
                _bufferSize = 1024;
                _buffer = Marshal.AllocHGlobal(_bufferSize);
            }

            uint size = (uint)_bufferSize;
            uint copied = GetRawInputData(hRawInput, RID_INPUT, _buffer, ref size, RawInputHeaderSize);
            if (copied == uint.MaxValue)
            {
                size = 0;
                if (GetRawInputData(hRawInput, RID_INPUT, IntPtr.Zero, ref size, RawInputHeaderSize) != 0 || size == 0 || size > int.MaxValue)
                    return;

                if (size > _bufferSize)
                {
                    Marshal.FreeHGlobal(_buffer);
                    _bufferSize = (int)size;
                    _buffer = Marshal.AllocHGlobal(_bufferSize);
                }

                copied = GetRawInputData(hRawInput, RID_INPUT, _buffer, ref size, RawInputHeaderSize);
                if (copied == uint.MaxValue || copied < RawInputHeaderSize)
                    return;
            }
            else if (copied < RawInputHeaderSize)
            {
                return;
            }

            if ((uint)Marshal.ReadInt32(_buffer, RawInputHeaderTypeOffset) != RIM_TYPEHID)
                return;

            if (!TryGetRawHidPayload(_buffer, copied, out IntPtr reports, out uint sizeHid, out uint count))
                return;

            IntPtr hDevice = Marshal.ReadIntPtr(_buffer, RawInputHeaderDeviceOffset);
            bool isNewHandle = !_devices.ContainsKey(hDevice);
            DeviceInfo? device = GetDevice(hDevice);
            if (isNewHandle)
                UpdateConnectionState(notify: true);
            if (device == null)
                return;

            for (uint i = 0; i < count; i++)
                ParseReport(device, reports + (int)(i * sizeHid), sizeHid);
        }

        private static bool TryGetRawHidPayload(IntPtr buffer, uint copied, out IntPtr reports, out uint sizeHid, out uint count)
        {
            reports = IntPtr.Zero;
            sizeHid = 0;
            count = 0;

            uint payloadOffset = RawInputHeaderSize + 8;
            if (copied < payloadOffset)
                return false;

            // RAWHID follows the header: dwSizeHid, dwCount, then dwCount reports.
            uint rawSizeHid = (uint)Marshal.ReadInt32(buffer, (int)RawInputHeaderSize);
            uint rawCount = (uint)Marshal.ReadInt32(buffer, (int)RawInputHeaderSize + 4);
            ulong remaining = copied - payloadOffset;
            if (rawSizeHid == 0 || rawCount == 0 || (ulong)rawCount * rawSizeHid > remaining)
                return false;

            reports = buffer + (int)payloadOffset;
            sizeHid = rawSizeHid;
            count = rawCount;
            return true;
        }

        private void ParseReport(DeviceInfo device, IntPtr report, uint length)
        {
            HIDP_DATA[] dataBuffer = device.DataBuffer;
            uint dataLength = (uint)dataBuffer.Length;
            if (HidP_GetData(HidP_Input, dataBuffer, ref dataLength, device.PreparsedData, report, length) != HIDP_STATUS_SUCCESS)
                return;

            ProcessReportData(device, dataBuffer, dataLength);
        }

        private void ProcessReportData(DeviceInfo device, HIDP_DATA[] dataList, uint dataLength)
        {
            ContactSlot[] slots = device.Slots;
            for (int i = 0; i < slots.Length; i++)
            {
                slots[i] = new ContactSlot { VendorOrientation = 4 };
            }

            uint contactCount = 0;
            bool buttonDown = false;
            DataMapping[] dataMap = device.DataMap;
            int count = (int)Math.Min(dataLength, (uint)dataList.Length);

            for (int i = 0; i < count; i++)
            {
                HIDP_DATA entry = dataList[i];
                uint dataIndex = entry.DataIndex;
                if (dataIndex >= (uint)dataMap.Length)
                    continue;

                DataMapping map = dataMap[dataIndex];
                switch (map.Field)
                {
                    case DataField.ContactCount:
                        contactCount = entry.RawValue;
                        break;
                    case DataField.ButtonDown:
                        buttonDown = entry.On;
                        break;
                    case DataField.X:
                        slots[map.Slot].X = entry.RawValue;
                        break;
                    case DataField.Y:
                        slots[map.Slot].Y = entry.RawValue;
                        break;
                    case DataField.ContactId:
                        slots[map.Slot].ContactId = entry.RawValue;
                        break;
                    case DataField.Tip:
                        slots[map.Slot].Tip = entry.On;
                        break;
                    case DataField.Confidence:
                        slots[map.Slot].Confidence = entry.On;
                        break;
                    case DataField.Pressure:
                        slots[map.Slot].Pressure = entry.RawValue;
                        break;
                    case DataField.VendorTouchMajor:
                        slots[map.Slot].VendorTouchMajor = entry.RawValue;
                        break;
                    case DataField.VendorTouchMinor:
                        slots[map.Slot].VendorTouchMinor = entry.RawValue;
                        break;
                    case DataField.VendorOrientation:
                        slots[map.Slot].VendorOrientation = entry.RawValue;
                        break;
                    case DataField.VendorFingerType:
                        slots[map.Slot].VendorFingerType = entry.RawValue;
                        break;
                }
            }

            // In hybrid reporting the first report of a frame carries the total contact
            // count and the following ones carry 0, with the rest of the contacts.
            if (contactCount > 0 || !device.HasPendingFrame)
            {
                device.ReusableFrame.SurfaceWidthMm = device.SurfaceWidthMm;
                device.ReusableFrame.SurfaceHeightMm = device.SurfaceHeightMm;
                device.ReusableFrame.ButtonDown = buttonDown;
                device.ReusableFrame.Contacts.Clear();
                device.HasPendingFrame = true;
                device.PendingContacts = (int)contactCount;
            }

            TouchFrame frame = device.ReusableFrame;

            for (int i = 0; i < slots.Length; i++)
            {
                if (device.PendingContacts <= 0)
                    break;
                device.PendingContacts--;

                ref readonly ContactSlot slot = ref slots[i];
                TouchContact c = new TouchContact
                {
                    Id = (int)slot.ContactId,
                    Tip = slot.Tip,
                    Confidence = slot.Confidence,
                    X = device.X.Normalize(slot.X),
                    Y = device.Y.Normalize(slot.Y),
                    Pressure = device.HasPressure ? (int)slot.Pressure : -1,
                    FingerType = -1,
                };

                if (device.HasVendorExtras)
                {
                    // Raw TouchMajor/TouchMinor, scaled like the Width/Height usages (<< 2).
                    c.MajorMm = (slot.VendorTouchMajor << 2) * device.ContactMmPerUnit;
                    c.MinorMm = (slot.VendorTouchMinor << 2) * device.ContactMmPerUnit;
                    c.FingerType = (int)slot.VendorFingerType;

                    // 4 = major axis along Y, 22.5 degrees per step, lower = turned clockwise.
                    c.AngleDeg = (4 - (int)(slot.VendorOrientation & 7)) * 22.5;
                }

                frame.Contacts.Add(c);
            }

            if (device.PendingContacts <= 0)
            {
                device.HasPendingFrame = false;
                FrameReceived?.Invoke(frame);
            }
        }

        private void ClearDevices()
        {
            foreach (DeviceInfo? device in _devices.Values)
                FreeDevice(device);
            _devices.Clear();
        }

        private void EvictDevice(IntPtr hDevice)
        {
            if (_devices.TryGetValue(hDevice, out DeviceInfo? device))
            {
                FreeDevice(device);
                _devices.Remove(hDevice);
            }
        }

        private static void FreeDevice(DeviceInfo? device)
        {
            if (device != null && device.PreparsedData != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(device.PreparsedData);
                device.PreparsedData = IntPtr.Zero;
            }
        }

        private void RefreshConnectedDevices()
        {
            uint count = 0;
            uint itemSize = (uint)Marshal.SizeOf<RAWINPUTDEVICELIST>();
            if (GetRawInputDeviceList(IntPtr.Zero, ref count, itemSize) == uint.MaxValue || count == 0)
            {
                UpdateConnectionState(notify: false);
                return;
            }

            IntPtr listPtr = Marshal.AllocHGlobal((int)(count * itemSize));
            try
            {
                uint retrieved = GetRawInputDeviceList(listPtr, ref count, itemSize);
                if (retrieved != uint.MaxValue)
                {
                    for (uint i = 0; i < retrieved; i++)
                    {
                        RAWINPUTDEVICELIST entry = Marshal.PtrToStructure<RAWINPUTDEVICELIST>(listPtr + (int)(i * itemSize));
                        if (entry.dwType == RIM_TYPEHID)
                            GetDevice(entry.hDevice);
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(listPtr);
            }

            UpdateConnectionState(notify: false);
        }

        private void UpdateConnectionState(bool notify)
        {
            bool hasTouchpad = false;
            foreach (DeviceInfo? device in _devices.Values)
            {
                if (device != null)
                {
                    hasTouchpad = true;
                    break;
                }
            }

            bool changed = hasTouchpad != HasConnectedTouchpad;
            HasConnectedTouchpad = hasTouchpad;

            if (notify && changed)
                ConnectionChanged?.Invoke(hasTouchpad);
        }

        private void ReportRuntimeError(Exception ex)
        {
            _runtimeErrorCount++;
            LastErrorMessage = ex.Message;

            long now = Environment.TickCount64;
            if (_lastErrorReportTick == long.MinValue || now - _lastErrorReportTick >= ErrorThrottleMs)
            {
                _lastErrorReportTick = now;
                ErrorOccurred?.Invoke(ex.Message);
            }
        }

        private static string FormatWin32Error(int errorCode)
        {
            if (errorCode == 0)
                return "";

            return new System.ComponentModel.Win32Exception(errorCode).Message;
        }

        private DeviceInfo? GetDevice(IntPtr hDevice)
        {
            if (_devices.TryGetValue(hDevice, out DeviceInfo? cached))
                return cached;

            DeviceInfo? device = DescribeDevice(hDevice);
            _devices[hDevice] = device;
            return device;
        }

        private static DeviceInfo? DescribeDevice(IntPtr hDevice)
        {
            uint size = 0;
            GetRawInputDeviceInfo(hDevice, RIDI_PREPARSEDDATA, IntPtr.Zero, ref size);
            if (size == 0)
                return null;

            IntPtr preparsed = Marshal.AllocHGlobal((int)size);
            bool keep = false;

            try
            {
                if (GetRawInputDeviceInfo(hDevice, RIDI_PREPARSEDDATA, preparsed, ref size) == uint.MaxValue)
                    return null;

                if (HidP_GetCaps(preparsed, out HIDP_CAPS caps) != HIDP_STATUS_SUCCESS)
                    return null;

                if (caps.UsagePage != PageDigitizer || caps.Usage != UsageTouchPad)
                    return null;

                if (caps.NumberInputDataIndices == 0)
                    return null;

                ushort capCount = caps.NumberInputValueCaps;
                if (capCount == 0)
                    return null;

                HIDP_VALUE_CAPS[] valueCaps = new HIDP_VALUE_CAPS[capCount];
                if (HidP_GetValueCaps(HidP_Input, valueCaps, ref capCount, preparsed) != HIDP_STATUS_SUCCESS)
                    return null;

                ushort buttonCapCount = caps.NumberInputButtonCaps;
                HIDP_BUTTON_CAPS[] buttonCaps = buttonCapCount > 0 ? new HIDP_BUTTON_CAPS[buttonCapCount] : Array.Empty<HIDP_BUTTON_CAPS>();
                if (buttonCapCount > 0 && HidP_GetButtonCaps(HidP_Input, buttonCaps, ref buttonCapCount, preparsed) != HIDP_STATUS_SUCCESS)
                    return null;

                uint maxDataLength = HidP_MaxDataListLength(HidP_Input, preparsed);
                if (maxDataLength == 0)
                    return null;

                DeviceInfo device = new DeviceInfo { PreparsedData = preparsed };
                HIDP_VALUE_CAPS? widthCap = null;

                for (int i = 0; i < capCount; i++)
                {
                    HIDP_VALUE_CAPS cap = valueCaps[i];

                    if (cap.UsagePage == PageGenericDesktop && cap.Covers(UsageX))
                    {
                        if (!device.FingerCollections.Contains(cap.LinkCollection))
                            device.FingerCollections.Add(cap.LinkCollection);
                        device.X = new Axis(cap);
                    }
                    if (cap.UsagePage == PageGenericDesktop && cap.Covers(UsageY))
                    {
                        device.Y = new Axis(cap);
                    }
                    else if (cap.UsagePage == PageDigitizer && cap.Covers(UsagePressure) && cap.LinkCollection != 0)
                    {
                        device.HasPressure = true;
                    }
                    else if (cap.UsagePage == PageDigitizer && cap.Covers(UsageWidth))
                    {
                        widthCap = cap;
                    }
                    else if (cap.UsagePage == PageVendor && cap.Covers(VendorFingerType))
                    {
                        device.HasVendorExtras = true;
                    }
                }

                if (device.FingerCollections.Count == 0)
                    return null;

                device.FingerCollections.Sort();
                device.DataMap = BuildDataMap(caps.NumberInputDataIndices, valueCaps, capCount, buttonCaps, buttonCapCount, device.FingerCollections);
                device.DataBuffer = new HIDP_DATA[maxDataLength];
                device.Slots = new ContactSlot[device.FingerCollections.Count];

                // Size of the surface; when the descriptor has no physical size, keep
                // the aspect ratio of the logical ranges.
                device.SurfaceWidthMm = device.X.SizeMm ?? 100.0;
                device.SurfaceHeightMm = device.Y.SizeMm ?? device.SurfaceWidthMm * device.Y.LogicalRange / Math.Max(1, device.X.LogicalRange);

                // The contact axes use the scale of the Width usage, or the X axis.
                Axis contactAxis = widthCap != null ? new Axis(widthCap.Value) : device.X;
                device.ContactMmPerUnit = contactAxis.MmPerUnit ?? device.SurfaceWidthMm / Math.Max(1, device.X.LogicalRange);

                keep = true;
                return device;
            }
            finally
            {
                if (!keep)
                    Marshal.FreeHGlobal(preparsed);
            }
        }

        private static DataMapping[] BuildDataMap(
            int dataIndexCount,
            HIDP_VALUE_CAPS[] valueCaps,
            int valueCapCount,
            HIDP_BUTTON_CAPS[] buttonCaps,
            int buttonCapCount,
            List<ushort> fingerCollections)
        {
            DataMapping[] dataMap = new DataMapping[dataIndexCount];
            Dictionary<ushort, ushort> linkToSlot = new Dictionary<ushort, ushort>(fingerCollections.Count);
            for (int i = 0; i < fingerCollections.Count; i++)
                linkToSlot[fingerCollections[i]] = (ushort)i;

            for (int i = 0; i < valueCapCount; i++)
            {
                HIDP_VALUE_CAPS cap = valueCaps[i];
                ushort usageMin = cap.UsageMin;
                ushort usageMax = cap.IsRange != 0 ? cap.UsageMax : cap.UsageMin;
                bool isFinger = linkToSlot.TryGetValue(cap.LinkCollection, out ushort slot);

                for (int u = usageMin; u <= usageMax; u++)
                {
                    int dataIndex = cap.DataIndexMin + (u - usageMin);
                    if ((uint)dataIndex >= (uint)dataMap.Length)
                        break;

                    if (!isFinger)
                    {
                        if (cap.UsagePage == PageDigitizer && u == UsageContactCount)
                            dataMap[dataIndex] = new DataMapping { Field = DataField.ContactCount };
                        continue;
                    }

                    DataField field = DataField.None;
                    if (cap.UsagePage == PageGenericDesktop)
                    {
                        if (u == UsageX)
                            field = DataField.X;
                        else if (u == UsageY)
                            field = DataField.Y;
                    }
                    else if (cap.UsagePage == PageDigitizer)
                    {
                        if (u == UsageContactId)
                            field = DataField.ContactId;
                        else if (u == UsagePressure)
                            field = DataField.Pressure;
                    }
                    else if (cap.UsagePage == PageVendor)
                    {
                        field = (ushort)u switch
                        {
                            VendorTouchMajor => DataField.VendorTouchMajor,
                            VendorTouchMinor => DataField.VendorTouchMinor,
                            VendorOrientation => DataField.VendorOrientation,
                            VendorFingerType => DataField.VendorFingerType,
                            _ => DataField.None,
                        };
                    }

                    if (field != DataField.None)
                        dataMap[dataIndex] = new DataMapping { Field = field, Slot = slot };
                }
            }

            for (int i = 0; i < buttonCapCount; i++)
            {
                HIDP_BUTTON_CAPS cap = buttonCaps[i];
                ushort usageMin = cap.UsageMin;
                ushort usageMax = cap.IsRange != 0 ? cap.UsageMax : cap.UsageMin;
                bool isFinger = linkToSlot.TryGetValue(cap.LinkCollection, out ushort slot);

                for (int u = usageMin; u <= usageMax; u++)
                {
                    int dataIndex = cap.DataIndexMin + (u - usageMin);
                    if ((uint)dataIndex >= (uint)dataMap.Length)
                        break;

                    if (!isFinger)
                    {
                        if (cap.UsagePage == PageButton && u == 1)
                            dataMap[dataIndex] = new DataMapping { Field = DataField.ButtonDown };
                        continue;
                    }

                    if (cap.UsagePage == PageDigitizer)
                    {
                        if (u == UsageTipSwitch)
                            dataMap[dataIndex] = new DataMapping { Field = DataField.Tip, Slot = slot };
                        else if (u == UsageConfidence)
                            dataMap[dataIndex] = new DataMapping { Field = DataField.Confidence, Slot = slot };
                    }
                }
            }

            return dataMap;
        }

        private enum DataField : byte
        {
            None = 0,
            ContactCount,
            ButtonDown,
            X,
            Y,
            ContactId,
            Tip,
            Confidence,
            Pressure,
            VendorTouchMajor,
            VendorTouchMinor,
            VendorOrientation,
            VendorFingerType,
        }

        private struct DataMapping
        {
            public DataField Field;
            public ushort Slot;
        }

        private struct ContactSlot
        {
            public uint X;
            public uint Y;
            public uint ContactId;
            public uint Pressure;
            public uint VendorTouchMajor;
            public uint VendorTouchMinor;
            public uint VendorOrientation;
            public uint VendorFingerType;
            public bool Tip;
            public bool Confidence;
        }

        private sealed class DeviceInfo
        {
            public IntPtr PreparsedData;
            public List<ushort> FingerCollections = new List<ushort>();
            public DataMapping[] DataMap = Array.Empty<DataMapping>();
            public HIDP_DATA[] DataBuffer = Array.Empty<HIDP_DATA>();
            public ContactSlot[] Slots = Array.Empty<ContactSlot>();
            public TouchFrame ReusableFrame = new TouchFrame { Contacts = new List<TouchContact>(16) };
            public bool HasPendingFrame;
            public int PendingContacts;
            public Axis X;
            public Axis Y;
            public bool HasPressure;
            public bool HasVendorExtras;
            public double SurfaceWidthMm;
            public double SurfaceHeightMm;
            public double ContactMmPerUnit;
        }

        private struct Axis
        {
            public int LogicalMin;
            public int LogicalRange;
            public double? MmPerUnit;

            public Axis(HIDP_VALUE_CAPS cap)
            {
                LogicalMin = cap.LogicalMin;
                LogicalRange = Math.Max(1, cap.LogicalMax - cap.LogicalMin);
                MmPerUnit = null;

                // Only SI or English linear lengths (cm or inch) are understood.
                double? unitMm = (cap.Units & 0xFF) switch
                {
                    0x11 => 10.0,
                    0x13 => 25.4,
                    _ => null,
                };

                int physicalRange = cap.PhysicalMax - cap.PhysicalMin;
                if (unitMm != null && physicalRange > 0)
                {
                    int exponent = (int)(cap.UnitsExp & 0xF);
                    if (exponent > 7)
                        exponent -= 16;

                    MmPerUnit = physicalRange * Math.Pow(10, exponent) * unitMm.Value / LogicalRange;
                }
            }

            public double? SizeMm => MmPerUnit * LogicalRange;

            public double Normalize(uint value) => Math.Clamp(((int)value - LogicalMin) / (double)LogicalRange, 0.0, 1.0);
        }

        // ---- Win32 ----

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTDEVICE
        {
            public ushort usUsagePage;
            public ushort usUsage;
            public uint dwFlags;
            public IntPtr hwndTarget;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTHEADER
        {
            public uint dwType;
            public uint dwSize;
            public IntPtr hDevice;
            public IntPtr wParam;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTDEVICELIST
        {
            public IntPtr hDevice;
            public uint dwType;
        }

        [StructLayout(LayoutKind.Sequential)]
        private unsafe struct HIDP_CAPS
        {
            public ushort Usage;
            public ushort UsagePage;
            public ushort InputReportByteLength;
            public ushort OutputReportByteLength;
            public ushort FeatureReportByteLength;
            public fixed ushort Reserved[17];
            public ushort NumberLinkCollectionNodes;
            public ushort NumberInputButtonCaps;
            public ushort NumberInputValueCaps;
            public ushort NumberInputDataIndices;
            public ushort NumberOutputButtonCaps;
            public ushort NumberOutputValueCaps;
            public ushort NumberOutputDataIndices;
            public ushort NumberFeatureButtonCaps;
            public ushort NumberFeatureValueCaps;
            public ushort NumberFeatureDataIndices;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HIDP_VALUE_CAPS
        {
            public ushort UsagePage;
            public byte ReportID;
            public byte IsAlias;
            public ushort BitField;
            public ushort LinkCollection;
            public ushort LinkUsage;
            public ushort LinkUsagePage;
            public byte IsRange;
            public byte IsStringRange;
            public byte IsDesignatorRange;
            public byte IsAbsolute;
            public byte HasNull;
            public byte Reserved;
            public ushort BitSize;
            public ushort ReportCount;
            public ushort Reserved2a;
            public ushort Reserved2b;
            public ushort Reserved2c;
            public ushort Reserved2d;
            public ushort Reserved2e;
            public uint UnitsExp;
            public uint Units;
            public int LogicalMin;
            public int LogicalMax;
            public int PhysicalMin;
            public int PhysicalMax;
            public ushort UsageMin; // NotRange.Usage when IsRange == 0
            public ushort UsageMax;
            public ushort StringMin;
            public ushort StringMax;
            public ushort DesignatorMin;
            public ushort DesignatorMax;
            public ushort DataIndexMin;
            public ushort DataIndexMax;

            public bool Covers(ushort usage) =>
                IsRange != 0 ? usage >= UsageMin && usage <= UsageMax : usage == UsageMin;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HIDP_BUTTON_CAPS
        {
            public ushort UsagePage;
            public byte ReportID;
            public byte IsAlias;
            public ushort BitField;
            public ushort LinkCollection;
            public ushort LinkUsage;
            public ushort LinkUsagePage;
            public byte IsRange;
            public byte IsStringRange;
            public byte IsDesignatorRange;
            public byte IsAbsolute;
            public ushort ReportCount;
            public ushort Reserved2;
            public uint Reserved0;
            public uint Reserved1;
            public uint Reserved2a;
            public uint Reserved3;
            public uint Reserved4;
            public uint Reserved5;
            public uint Reserved6;
            public uint Reserved7;
            public uint Reserved8;
            public ushort UsageMin; // NotRange.Usage when IsRange == 0
            public ushort UsageMax;
            public ushort StringMin;
            public ushort StringMax;
            public ushort DesignatorMin;
            public ushort DesignatorMax;
            public ushort DataIndexMin;
            public ushort DataIndexMax;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HIDP_DATA
        {
            public ushort DataIndex;
            public ushort Reserved;
            public uint RawValue;

            public bool On => (RawValue & 0xFF) != 0;
        }

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);

        [LibraryImport("user32.dll")]
        private static partial uint GetRawInputData(IntPtr hRawInput, uint uiCommand, IntPtr pData, ref uint pcbSize, uint cbSizeHeader);

        [LibraryImport("user32.dll", EntryPoint = "GetRawInputDeviceInfoW")]
        private static partial uint GetRawInputDeviceInfo(IntPtr hDevice, uint uiCommand, IntPtr pData, ref uint pcbSize);

        [LibraryImport("user32.dll")]
        private static partial uint GetRawInputDeviceList(IntPtr pRawInputDeviceList, ref uint puiNumDevices, uint cbSize);

        [LibraryImport("comctl32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static unsafe partial bool SetWindowSubclass(IntPtr hWnd, delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, UIntPtr, UIntPtr, IntPtr> pfnSubclass, UIntPtr uIdSubclass, UIntPtr dwRefData);

        [LibraryImport("comctl32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static unsafe partial bool RemoveWindowSubclass(IntPtr hWnd, delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, UIntPtr, UIntPtr, IntPtr> pfnSubclass, UIntPtr uIdSubclass);

        [LibraryImport("comctl32.dll")]
        private static partial IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

        [LibraryImport("hid.dll")]
        private static partial int HidP_GetCaps(IntPtr PreparsedData, out HIDP_CAPS Capabilities);

        [LibraryImport("hid.dll")]
        private static partial int HidP_GetValueCaps(int ReportType, [Out] HIDP_VALUE_CAPS[] ValueCaps, ref ushort ValueCapsLength, IntPtr PreparsedData);

        [LibraryImport("hid.dll")]
        private static partial int HidP_GetButtonCaps(int ReportType, [Out] HIDP_BUTTON_CAPS[] ButtonCaps, ref ushort ButtonCapsLength, IntPtr PreparsedData);

        [LibraryImport("hid.dll")]
        private static partial uint HidP_MaxDataListLength(int ReportType, IntPtr PreparsedData);

        [LibraryImport("hid.dll")]
        private static partial int HidP_GetData(int ReportType, [Out] HIDP_DATA[] DataList, ref uint DataLength, IntPtr PreparsedData, IntPtr Report, uint ReportLength);
    }
}
