using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace SleepInOneHour
{
    public enum GuardState
    {
        Initializing,
        CountdownDark,
        PreparingToSleep,
        Sleeping,
        ClassifyingWake,
        ObservingAmbiguousWake,
        NetworkAwakeDark,
        Stopping,
        Exited,
        Faulted
    }

    public enum ObservedDisplayStatus
    {
        Unknown = -1,
        Off = 0,
        On = 1,
        Dimmed = 2
    }

    public enum WakeClassification
    {
        Ambiguous,
        Keyboard,
        Network,
        Rejected
    }

    public enum MouseActivityKind
    {
        None,
        Motion,
        Click,
        Wheel
    }

    public sealed class GuardOptions
    {
        public int DelaySeconds = 3600;
        public int WakeObservationSeconds = 5;
        public int MaxSleepRetries = 5;
        public int MaxRejectedWakes = 5;
        public int RejectedWakeWindowSeconds = 300;
        public int DisplayFallbackIntervalMs = 2000;
        public int LaunchKeySettleMs = 350;
        public int DisplayOscillationLimit = 12;
        public int DisplayOscillationWindowSeconds = 15;
        public bool StayAwakeAfterResume = true;
        public bool MonitorOnly = false;
        public bool DebugMode = false;
        public string SessionId = "";
        public string LogFilePath = "";
        public string CancelEventName = "Local\\SleepInOneHour_Cancel_v1";
        public string[] AllowedKeyboardPatterns = new[] { @"^HID Keyboard Device(?: \(\d+\))?$" };
        public string[] AllowedNetworkPatterns = new[] { @"^Realtek Gaming 2\.5GbE Family Controller(?: \(\d+\))?$" };
    }

    public sealed class PolicyAction
    {
        public bool RequestDisplayOff;
        public bool RequestFinalDisplayOn;
        public bool AcquireSystemRequired;
        public bool ReleaseSystemRequired;
        public bool BeginSuspend;
        public bool ScheduleRetrySuspend;
        public int RetryBackoffMs;
        public bool QueryLastWake;
        public int WakeGeneration;
        public bool ExitGuard;
        public string Reason = "";
    }

    public sealed class GuardPolicyEngine
    {
        private readonly GuardOptions _options;
        private readonly Queue<double> _rejectedWakeTimestamps = new Queue<double>();
        private readonly Queue<double> _unexpectedDisplayOnTimestamps = new Queue<double>();

        private GuardState _state = GuardState.Initializing;
        private int _policyGeneration = 1;
        private int _wakeGeneration = 0;
        private double _armedAtSec = 0;
        private double _countdownDeadlineSec = 0;
        private double _observationDeadlineSec = 0;
        private double _resumeWindowStartSec = -9999;
        private double _lastKeyboardInputSec = -9999;
        private double _lastMouseInputSec = -9999;
        private MouseActivityKind _lastMouseKindInWakeWindow = MouseActivityKind.None;
        private int _consecutiveSuspendFailures = 0;
        private bool _hasObservedKeyboardInResume = false;
        private bool _hasObservedMouseInResume = false;

        public GuardPolicyEngine(GuardOptions options)
        {
            if (options == null) throw new ArgumentNullException("options");
            _options = options;
        }

        public GuardState State { get { return _state; } }
        public int PolicyGeneration { get { return _policyGeneration; } }
        public int WakeGeneration { get { return _wakeGeneration; } }
        public bool IsTerminal { get { return _state == GuardState.Stopping || _state == GuardState.Exited || _state == GuardState.Faulted; } }

        public PolicyAction Arm(double nowSec)
        {
            _armedAtSec = nowSec;
            if (_options.MonitorOnly)
            {
                TransitionTo(GuardState.NetworkAwakeDark);
                return new PolicyAction
                {
                    AcquireSystemRequired = true,
                    RequestDisplayOff = true,
                    Reason = "MonitorOnly armed (dark until physical keyboard)"
                };
            }

            _countdownDeadlineSec = nowSec + _options.DelaySeconds;
            TransitionTo(GuardState.CountdownDark);
            return new PolicyAction
            {
                AcquireSystemRequired = true,
                RequestDisplayOff = true,
                Reason = string.Format("CountdownDark started: {0}s", _options.DelaySeconds)
            };
        }

        public PolicyAction OnTick(double nowSec)
        {
            if (IsTerminal) return new PolicyAction();

            if (_state == GuardState.CountdownDark && nowSec >= _countdownDeadlineSec)
            {
                TransitionTo(GuardState.PreparingToSleep);
                _wakeGeneration++;
                return new PolicyAction
                {
                    RequestDisplayOff = true,
                    ReleaseSystemRequired = true,
                    BeginSuspend = true,
                    WakeGeneration = _wakeGeneration,
                    Reason = "Countdown deadline reached"
                };
            }

            if (_state == GuardState.ObservingAmbiguousWake && nowSec >= _observationDeadlineSec)
            {
                if (_hasObservedKeyboardInResume)
                {
                    return TriggerTerminalExit("Physical keyboard observed during wake window");
                }
                return RejectWake("Observation window expired without physical keyboard evidence", nowSec);
            }

            return new PolicyAction();
        }

        public PolicyAction OnPhysicalKeyboard(double nowSec)
        {
            if (_state == GuardState.Stopping || _state == GuardState.Exited)
            {
                return new PolicyAction();
            }

            if (_state == GuardState.CountdownDark &&
                (nowSec - _armedAtSec) * 1000.0 < _options.LaunchKeySettleMs)
            {
                return new PolicyAction { Reason = "Ignored launch-settle keyboard event" };
            }

            _lastKeyboardInputSec = nowSec;
            if (_state == GuardState.ClassifyingWake || _state == GuardState.ObservingAmbiguousWake || _state == GuardState.Sleeping)
            {
                _hasObservedKeyboardInResume = true;
            }

            return TriggerTerminalExit("Physical keyboard key-down; exiting strict mode");
        }

        public PolicyAction OnPhysicalMouse(double nowSec, MouseActivityKind kind)
        {
            if (kind == MouseActivityKind.None || IsTerminal)
            {
                return new PolicyAction();
            }

            _lastMouseInputSec = nowSec;
            if (_state == GuardState.ClassifyingWake || _state == GuardState.ObservingAmbiguousWake)
            {
                _hasObservedMouseInResume = true;
                _lastMouseKindInWakeWindow = kind;
            }

            // Mouse never authorizes displays or cancels guard; only ensures dark during active dark states
            if (_state == GuardState.CountdownDark || _state == GuardState.NetworkAwakeDark || _state == GuardState.ObservingAmbiguousWake)
            {
                return new PolicyAction
                {
                    RequestDisplayOff = true,
                    Reason = "Mouse activity (" + kind + ") during dark guard"
                };
            }

            return new PolicyAction();
        }

        public PolicyAction OnPowerBroadcastSuspend()
        {
            if (_state == GuardState.PreparingToSleep)
            {
                TransitionTo(GuardState.Sleeping);
                return new PolicyAction { Reason = "OS suspend notification received" };
            }
            return new PolicyAction();
        }

        public PolicyAction OnPowerBroadcastResume(int eventType, double nowSec)
        {
            // PBT_APMRESUMESUSPEND (0x0007) alone does NOT prove keyboard wake and must NOT exit.
            return new PolicyAction { Reason = "Observed resume broadcast " + eventType };
        }

        public PolicyAction OnSuspendReturned(bool ok, int win32Err, int expectedGen, int wakeGen, double nowSec)
        {
            if (IsTerminal)
            {
                return new PolicyAction { Reason = "Ignored suspend return in terminal state" };
            }

            if (_state != GuardState.PreparingToSleep && _state != GuardState.Sleeping)
            {
                return new PolicyAction { Reason = "Ignored stale suspend return" };
            }

            if (!ok)
            {
                _consecutiveSuspendFailures++;
                if (_consecutiveSuspendFailures >= _options.MaxSleepRetries)
                {
                    TransitionTo(GuardState.Faulted);
                    return new PolicyAction
                    {
                        ReleaseSystemRequired = true,
                        RequestFinalDisplayOn = true,
                        ExitGuard = true,
                        Reason = "Suspend retry budget exhausted (err=" + win32Err + "); failing open and restoring"
                    };
                }

                int backoffMs = Math.Min(15000, 1000 * (1 << (_consecutiveSuspendFailures - 1)));
                return new PolicyAction
                {
                    ScheduleRetrySuspend = true,
                    RetryBackoffMs = backoffMs,
                    Reason = string.Format("SetSuspendState failed ({0}/{1}, err={2})", _consecutiveSuspendFailures, _options.MaxSleepRetries, win32Err)
                };
            }

            _consecutiveSuspendFailures = 0;
            _resumeWindowStartSec = nowSec;
            _hasObservedKeyboardInResume = (_lastKeyboardInputSec >= _resumeWindowStartSec - 0.5);
            _hasObservedMouseInResume = false;
            _lastMouseKindInWakeWindow = MouseActivityKind.None;

            if (_hasObservedKeyboardInResume)
            {
                return TriggerTerminalExit("Physical keyboard input already observed at resume");
            }

            TransitionTo(GuardState.ClassifyingWake);
            return new PolicyAction
            {
                RequestDisplayOff = true,
                AcquireSystemRequired = true,
                QueryLastWake = true,
                WakeGeneration = wakeGen,
                Reason = "System resumed; classifying wake source"
            };
        }

        public PolicyAction OnWakeClassified(WakeClassification kind, int wakeGen, double nowSec)
        {
            if (IsTerminal || _state != GuardState.ClassifyingWake || wakeGen != _wakeGeneration)
            {
                return new PolicyAction { Reason = "Ignored stale wake classification" };
            }

            if (_hasObservedKeyboardInResume || _lastKeyboardInputSec >= _resumeWindowStartSec)
            {
                return TriggerTerminalExit("Physical keyboard observed during wake classification");
            }

            switch (kind)
            {
                case WakeClassification.Keyboard:
                    return TriggerTerminalExit("Explicit approved keyboard wake source");

                case WakeClassification.Network:
                    TransitionTo(GuardState.NetworkAwakeDark);
                    return new PolicyAction
                    {
                        AcquireSystemRequired = _options.StayAwakeAfterResume,
                        ReleaseSystemRequired = !_options.StayAwakeAfterResume,
                        RequestDisplayOff = true,
                        Reason = "Approved wired NIC wake; staying awake with monitors off until physical keyboard"
                    };

                case WakeClassification.Rejected:
                    return RejectWake("Disallowed wake source", nowSec);

                default:
                    _observationDeadlineSec = nowSec + _options.WakeObservationSeconds;
                    TransitionTo(GuardState.ObservingAmbiguousWake);
                    return new PolicyAction
                    {
                        RequestDisplayOff = true,
                        Reason = string.Format("Ambiguous wake (mouseObserved={0}:{1}); observing {2}s for physical keyboard",
                            _hasObservedMouseInResume, _lastMouseKindInWakeWindow, _options.WakeObservationSeconds)
                    };
            }
        }

        public PolicyAction OnObservedDisplayChanged(ObservedDisplayStatus status, double nowSec)
        {
            if (IsTerminal || _state == GuardState.PreparingToSleep || _state == GuardState.Sleeping)
            {
                return new PolicyAction();
            }

            if (status == ObservedDisplayStatus.On || status == ObservedDisplayStatus.Dimmed)
            {
                _unexpectedDisplayOnTimestamps.Enqueue(nowSec);
                while (_unexpectedDisplayOnTimestamps.Count > 0 &&
                       (nowSec - _unexpectedDisplayOnTimestamps.Peek()) > _options.DisplayOscillationWindowSeconds)
                {
                    _unexpectedDisplayOnTimestamps.Dequeue();
                }

                if (_unexpectedDisplayOnTimestamps.Count >= _options.DisplayOscillationLimit)
                {
                    TransitionTo(GuardState.Faulted);
                    return new PolicyAction
                    {
                        ReleaseSystemRequired = true,
                        RequestFinalDisplayOn = true,
                        ExitGuard = true,
                        Reason = string.Format("Display oscillation circuit breaker tripped ({0} events in {1}s); restoring desktop",
                            _unexpectedDisplayOnTimestamps.Count, _options.DisplayOscillationWindowSeconds)
                    };
                }

                return new PolicyAction
                {
                    RequestDisplayOff = true,
                    Reason = "Unexpected display-" + status + " while dark guard active"
                };
            }

            return new PolicyAction();
        }

        public PolicyAction TriggerTerminalExit(string reason)
        {
            if (_state == GuardState.Stopping || _state == GuardState.Exited)
            {
                return new PolicyAction();
            }

            TransitionTo(GuardState.Stopping);
            return new PolicyAction
            {
                ReleaseSystemRequired = true,
                RequestFinalDisplayOn = true,
                ExitGuard = true,
                Reason = reason
            };
        }

        public void MarkExited()
        {
            TransitionTo(GuardState.Exited);
        }

        public bool CanDispatchDisplayCommand(bool on, int expectedGeneration)
        {
            if (on)
            {
                return (_state == GuardState.Stopping || _state == GuardState.Faulted || _state == GuardState.Exited) &&
                       expectedGeneration == _policyGeneration;
            }
            return !IsTerminal && expectedGeneration == _policyGeneration;
        }

        private PolicyAction RejectWake(string reason, double nowSec)
        {
            _rejectedWakeTimestamps.Enqueue(nowSec);
            while (_rejectedWakeTimestamps.Count > 0 &&
                   (nowSec - _rejectedWakeTimestamps.Peek()) > _options.RejectedWakeWindowSeconds)
            {
                _rejectedWakeTimestamps.Dequeue();
            }

            if (_rejectedWakeTimestamps.Count >= _options.MaxRejectedWakes)
            {
                TransitionTo(GuardState.Faulted);
                return new PolicyAction
                {
                    ReleaseSystemRequired = true,
                    RequestFinalDisplayOn = true,
                    ExitGuard = true,
                    Reason = string.Format("Rejected-wake circuit breaker tripped ({0}/{1} in {2}s); failing open and restoring",
                        _rejectedWakeTimestamps.Count, _options.MaxRejectedWakes, _options.RejectedWakeWindowSeconds)
                };
            }

            TransitionTo(GuardState.PreparingToSleep);
            _wakeGeneration++;
            return new PolicyAction
            {
                RequestDisplayOff = true,
                ReleaseSystemRequired = true,
                BeginSuspend = true,
                WakeGeneration = _wakeGeneration,
                Reason = string.Format("{0}; resuspend ({1}/{2} in {3}s)",
                    reason, _rejectedWakeTimestamps.Count, _options.MaxRejectedWakes, _options.RejectedWakeWindowSeconds)
            };
        }

        private void TransitionTo(GuardState next)
        {
            _state = next;
            _policyGeneration++;
        }
    }

    public sealed class SessionLogger : IDisposable
    {
        private readonly object _sync = new object();
        private readonly StreamWriter _writer;
        private readonly bool _debugMode;
        private bool _disposed;

        public SessionLogger(string logFilePath, bool debugMode)
        {
            _debugMode = debugMode;
            if (!string.IsNullOrEmpty(logFilePath))
            {
                string dir = Path.GetDirectoryName(logFilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                _writer = new StreamWriter(logFilePath, true, new UTF8Encoding(false))
                {
                    AutoFlush = false
                };
            }
        }

        public void Info(string message) { Write("INFO", message, false); }
        public void Warn(string message) { Write("WARN", message, true); }
        public void Error(string message) { Write("ERROR", message, true); }
        public void Debug(string message)
        {
            if (_debugMode) Write("DEBUG", message, false);
        }

        public void Flush()
        {
            lock (_sync)
            {
                if (_writer != null && !_disposed)
                {
                    _writer.Flush();
                }
            }
        }

        private void Write(string level, string message, bool flushImmediately)
        {
            string line = string.Format("{0:yyyy-MM-dd HH:mm:ss.fff} [{1}] {2}", DateTime.Now, level, message);
            lock (_sync)
            {
                if (_writer != null && !_disposed)
                {
                    _writer.WriteLine(line);
                    if (flushImmediately)
                    {
                        _writer.Flush();
                    }
                }
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                if (_writer != null)
                {
                    try { _writer.Flush(); } catch { }
                    try { _writer.Dispose(); } catch { }
                }
            }
        }
    }

    public static class NativeMethods
    {
        public const int WM_INPUT = 0x00FF;
        public const int WM_POWERBROADCAST = 0x0218;
        public const int WM_HOTKEY = 0x0312;
        public const int WM_SYSCOMMAND = 0x0112;
        public const int SC_MONITORPOWER = 0xF170;

        public const int PBT_APMSUSPEND = 0x0004;
        public const int PBT_APMRESUMESUSPEND = 0x0007;
        public const int PBT_APMRESUMEAUTOMATIC = 0x0012;
        public const int PBT_POWERSETTINGCHANGE = 0x8013;

        public const int RID_INPUT = 0x10000003;
        public const int RIM_TYPEMOUSE = 0;
        public const int RIM_TYPEKEYBOARD = 1;
        public const int RIDEV_INPUTSINK = 0x00000100;
        public const int RIDEV_REMOVE = 0x00000001;

        public const int RI_KEY_BREAK = 0x0001;
        public const int WM_KEYDOWN = 0x0100;
        public const int WM_SYSKEYDOWN = 0x0104;

        public const ushort RI_MOUSE_WHEEL = 0x0400;
        public const ushort RI_MOUSE_HWHEEL = 0x0800;
        public const ushort RI_MOUSE_BUTTON_MASK = 0x03FF;

        public const uint MOD_ALT = 0x0001;
        public const uint MOD_CONTROL = 0x0002;
        public const uint MOD_NOREPEAT = 0x4000;
        public const uint VK_F12 = 0x7B;

        public const uint DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;
        public const uint SMTO_ABORTIFHUNG = 0x0002;
        public const uint POWER_REQUEST_CONTEXT_VERSION = 0;
        public const uint POWER_REQUEST_CONTEXT_SIMPLE_STRING = 0x00000001;

        public static readonly IntPtr HWND_BROADCAST = new IntPtr(0xFFFF);
        public static Guid GUID_SESSION_DISPLAY_STATUS = new Guid("6fe69556-704a-47a0-8f24-c28d936fda47");

        public enum PowerRequestType
        {
            PowerRequestDisplayRequired = 0,
            PowerRequestSystemRequired = 1,
            PowerRequestAwayModeRequired = 2,
            PowerRequestExecutionRequired = 3
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RAWINPUTDEVICE
        {
            public ushort usUsagePage;
            public ushort usUsage;
            public uint dwFlags;
            public IntPtr hwndTarget;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RAWINPUTHEADER
        {
            public uint dwType;
            public uint dwSize;
            public IntPtr hDevice;
            public IntPtr wParam;
        }

        [StructLayout(LayoutKind.Explicit)]
        public struct RAWMOUSE
        {
            [FieldOffset(0)] public ushort usFlags;
            [FieldOffset(4)] public uint ulButtons;
            [FieldOffset(4)] public ushort usButtonFlags;
            [FieldOffset(6)] public ushort usButtonData;
            [FieldOffset(8)] public uint ulRawButtons;
            [FieldOffset(12)] public int lLastX;
            [FieldOffset(16)] public int lLastY;
            [FieldOffset(20)] public uint ulExtraInformation;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RAWKEYBOARD
        {
            public ushort MakeCode;
            public ushort Flags;
            public ushort Reserved;
            public ushort VKey;
            public uint Message;
            public uint ExtraInformation;
        }

        [StructLayout(LayoutKind.Explicit)]
        public struct RAWINPUTDATA
        {
            [FieldOffset(0)] public RAWMOUSE mouse;
            [FieldOffset(0)] public RAWKEYBOARD keyboard;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RAWINPUT
        {
            public RAWINPUTHEADER header;
            public RAWINPUTDATA data;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct POWERBROADCAST_SETTING
        {
            public Guid PowerSetting;
            public uint DataLength;
            public byte Data;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct POWER_REQUEST_CONTEXT
        {
            public uint Version;
            public uint Flags;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string SimpleReasonString;
        }

        public delegate bool ConsoleCtrlDelegate(uint ctrlType);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterRawInputDevices(
            [In] RAWINPUTDEVICE[] pRawInputDevices,
            uint uiNumDevices,
            uint cbSize);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint GetRawInputData(
            IntPtr hRawInput,
            uint uiCommand,
            IntPtr pData,
            ref uint pcbSize,
            uint cbSizeHeader);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr RegisterPowerSettingNotification(
            IntPtr hRecipient,
            ref Guid PowerSettingGuid,
            uint Flags);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnregisterPowerSettingNotification(IntPtr Handle);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern IntPtr SendMessageTimeout(
            IntPtr hWnd,
            uint Msg,
            IntPtr wParam,
            IntPtr lParam,
            uint fuFlags,
            uint uTimeout,
            out IntPtr lpdwResult);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern bool SendNotifyMessage(
            IntPtr hWnd,
            uint Msg,
            IntPtr wParam,
            IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr PowerCreateRequest(ref POWER_REQUEST_CONTEXT Context);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool PowerSetRequest(IntPtr PowerRequest, PowerRequestType RequestType);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool PowerClearRequest(IntPtr PowerRequest, PowerRequestType RequestType);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr hObject);

        [DllImport("PowrProf.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool SetSuspendState(
            [MarshalAs(UnmanagedType.U1)] bool hibernate,
            [MarshalAs(UnmanagedType.U1)] bool force,
            [MarshalAs(UnmanagedType.U1)] bool disableWakeEvents);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetConsoleCtrlHandler(ConsoleCtrlDelegate HandlerRoutine, bool Add);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool CreateProcess(
            string lpApplicationName,
            string lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string lpCurrentDirectory,
            ref STARTUPINFO lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct STARTUPINFO
        {
            public uint cb;
            public string lpReserved;
            public string lpDesktop;
            public string lpTitle;
            public uint dwX;
            public uint dwY;
            public uint dwXSize;
            public uint dwYSize;
            public uint dwXCountChars;
            public uint dwYCountChars;
            public uint dwFillAttribute;
            public uint dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public uint dwProcessId;
            public uint dwThreadId;
        }
    }

    public static class DetachedLauncher
    {
        private const uint CREATE_NO_WINDOW = 0x08000000;
        private const uint CREATE_NEW_PROCESS_GROUP = 0x00000200;
        private const uint STARTF_USESHOWWINDOW = 0x00000001;
        private const short SW_HIDE = 0;

        public static int StartDetachedHidden(string exePath, string commandLine)
        {
            var si = new NativeMethods.STARTUPINFO
            {
                cb = (uint)Marshal.SizeOf(typeof(NativeMethods.STARTUPINFO)),
                dwFlags = STARTF_USESHOWWINDOW,
                wShowWindow = SW_HIDE
            };
            NativeMethods.PROCESS_INFORMATION pi;
            bool ok = NativeMethods.CreateProcess(
                exePath,
                commandLine,
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP,
                IntPtr.Zero,
                null,
                ref si,
                out pi);

            if (!ok)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateProcess failed for detached watchdog.");
            }

            int pid = (int)pi.dwProcessId;
            if (pi.hThread != IntPtr.Zero) NativeMethods.CloseHandle(pi.hThread);
            if (pi.hProcess != IntPtr.Zero) NativeMethods.CloseHandle(pi.hProcess);
            return pid;
        }
    }

    public static class WakeClassifier
    {
        public static WakeClassification ClassifyOutput(
            string lastWakeText,
            string[] allowedKeyboardPatterns,
            string[] allowedNetworkPatterns)
        {
            if (string.IsNullOrWhiteSpace(lastWakeText))
            {
                return WakeClassification.Ambiguous;
            }

            var lines = lastWakeText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var deviceNames = new List<string>();
            bool hasUsbController = false;
            bool hasUnknownType = false;

            foreach (var rawLine in lines)
            {
                string line = rawLine.Trim();
                int colon = line.IndexOf(':');
                if (colon > 0)
                {
                    string key = line.Substring(0, colon).Trim();
                    string val = line.Substring(colon + 1).Trim();
                    if (key.Equals("Friendly Name", StringComparison.OrdinalIgnoreCase) ||
                        key.Equals("Description", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.IsNullOrEmpty(val))
                        {
                            deviceNames.Add(val);
                        }
                    }
                    else if (key.Equals("Type", StringComparison.OrdinalIgnoreCase) &&
                             val.IndexOf("Unknown", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        hasUnknownType = true;
                    }
                }

                if (line.IndexOf("USB xHCI", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    line.IndexOf("USB Host", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    line.IndexOf("eXtensible Host Controller", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    hasUsbController = true;
                }
            }

            foreach (var name in deviceNames)
            {
                if (MatchesAny(name, allowedKeyboardPatterns))
                {
                    return WakeClassification.Keyboard;
                }
            }

            foreach (var name in deviceNames)
            {
                if (MatchesAny(name, allowedNetworkPatterns))
                {
                    return WakeClassification.Network;
                }
            }

            foreach (var name in deviceNames)
            {
                if (name.IndexOf("mouse", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Razer", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Naga", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return WakeClassification.Rejected;
                }
            }

            if (hasUsbController || hasUnknownType || deviceNames.Count == 0)
            {
                return WakeClassification.Ambiguous;
            }

            return WakeClassification.Rejected;
        }

        private static bool MatchesAny(string value, string[] patterns)
        {
            if (patterns == null) return false;
            foreach (var p in patterns)
            {
                if (!string.IsNullOrEmpty(p) && Regex.IsMatch(value, p, RegexOptions.IgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }
    }

    public sealed class DisplayCommandDispatcher : IDisposable
    {
        private readonly IntPtr _targetHwnd;
        private readonly SessionLogger _logger;
        private readonly GuardPolicyEngine _engine;
        private readonly object _sync = new object();
        private readonly AutoResetEvent _signal = new AutoResetEvent(false);
        private readonly Thread _worker;
        private bool _pending;
        private bool _desiredOn;
        private int _desiredGeneration;
        private volatile bool _disposing;

        public DisplayCommandDispatcher(IntPtr targetHwnd, SessionLogger logger, GuardPolicyEngine engine)
        {
            _targetHwnd = targetHwnd;
            _logger = logger;
            _engine = engine;
            _worker = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = "DisplayCommandDispatcher"
            };
            _worker.Start();
        }

        public void RequestOff(int generation)
        {
            if (_disposing) return;
            lock (_sync)
            {
                if (!_engine.CanDispatchDisplayCommand(false, generation)) return;
                _desiredOn = false;
                _desiredGeneration = generation;
                _pending = true;
            }
            _signal.Set();
        }

        public void QuiesceAndSendFinalOn()
        {
            lock (_sync)
            {
                _pending = false;
            }
            _disposing = true;
            _signal.Set();
            try { _worker.Join(1200); } catch { }
            BestEffortDisplaysOn();
            _logger.Info("Display dispatcher quiesced; final displays-on issued.");
        }

        private void WorkerLoop()
        {
            while (!_disposing)
            {
                _signal.WaitOne(500);
                if (_disposing) break;

                bool on;
                int gen;
                lock (_sync)
                {
                    if (!_pending) continue;
                    _pending = false;
                    on = _desiredOn;
                    gen = _desiredGeneration;
                }

                if (!_engine.CanDispatchDisplayCommand(on, gen))
                {
                    _logger.Debug(string.Format("Skipped stale display command ({0}) gen={1} in state={2}", on ? "ON" : "OFF", gen, _engine.State));
                    continue;
                }

                IssueCommand(on, gen);
            }
        }

        private void IssueCommand(bool on, int generation)
        {
            IntPtr power = new IntPtr(on ? -1 : 2);
            IntPtr result;
            IntPtr sent = NativeMethods.SendMessageTimeout(
                _targetHwnd,
                NativeMethods.WM_SYSCOMMAND,
                new IntPtr(NativeMethods.SC_MONITORPOWER),
                power,
                NativeMethods.SMTO_ABORTIFHUNG,
                500,
                out result);

            if (sent == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                if (_engine.CanDispatchDisplayCommand(on, generation))
                {
                    _logger.Debug(string.Format("Owned-window SC_MONITORPOWER({0}) gen={1} timed out/failed (err={2}); using SendNotifyMessage fallback.", on ? "ON" : "OFF", generation, err));
                    NativeMethods.SendNotifyMessage(
                        NativeMethods.HWND_BROADCAST,
                        NativeMethods.WM_SYSCOMMAND,
                        new IntPtr(NativeMethods.SC_MONITORPOWER),
                        power);
                }
            }
            else
            {
                _logger.Debug(string.Format("Issued SC_MONITORPOWER({0}) gen={1} via owned window.", on ? "ON" : "OFF", generation));
            }
        }

        public static void BestEffortDisplaysOn()
        {
            try
            {
                NativeMethods.SendNotifyMessage(
                    NativeMethods.HWND_BROADCAST,
                    NativeMethods.WM_SYSCOMMAND,
                    new IntPtr(NativeMethods.SC_MONITORPOWER),
                    new IntPtr(-1));
            }
            catch { }
        }

        public void Dispose()
        {
            if (!_disposing)
            {
                _disposing = true;
                _signal.Set();
                try { _worker.Join(1000); } catch { }
            }
            _signal.Dispose();
        }
    }

    public sealed class SleepGuardForm : Form
    {
        private const int EMERGENCY_HOTKEY_ID = 0x5101;
        private readonly GuardOptions _options;
        private readonly SessionLogger _logger;
        private readonly GuardPolicyEngine _engine;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();

        private ObservedDisplayStatus _observedDisplayStatus = ObservedDisplayStatus.Unknown;
        private double _lastOffDispatchSec = -9999;
        private bool _rawInputRegistered = false;
        private bool _hotKeyRegistered = false;
        private IntPtr _powerNotifyHandle = IntPtr.Zero;
        private IntPtr _powerRequestHandle = IntPtr.Zero;
        private bool _powerRequestActive = false;

        private DisplayCommandDispatcher _displayDispatcher;
        private System.Windows.Forms.Timer _tickTimer;
        private System.Windows.Forms.Timer _heartbeatTimer;
        private EventWaitHandle _cancelEvent;
        private RegisteredWaitHandle _cancelWaitHandle;
        private NativeMethods.ConsoleCtrlDelegate _consoleCtrlHandler;

        private long _keyboardEventCount = 0;
        private long _mouseMotionCount = 0;
        private long _mouseClickCount = 0;
        private long _mouseWheelCount = 0;
        private long _injectedIgnoredCount = 0;

        public SleepGuardForm(GuardOptions options, SessionLogger logger)
        {
            if (options == null) throw new ArgumentNullException("options");
            if (logger == null) throw new ArgumentNullException("logger");
            _options = options;
            _logger = logger;
            _engine = new GuardPolicyEngine(options);

            Text = "Sleep in 1 Hour";
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            Opacity = 0;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-20000, -20000);
            Size = new Size(1, 1);
        }

        private static double NowMonotonicSec()
        {
            return (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            try
            {
                InitializeGuard();
            }
            catch (Exception ex)
            {
                _logger.Error("Guard initialization failed: " + ex);
                ExecutePolicyAction(_engine.TriggerTerminalExit("Initialization failed"), NowMonotonicSec());
            }
        }

        private void InitializeGuard()
        {
            CreatePowerRequest();
            RegisterRawInput();
            RegisterDisplayNotifications();
            RegisterEmergencyHotKey();
            RegisterCancelChannel();
            RegisterConsoleCloseHandler();

            _displayDispatcher = new DisplayCommandDispatcher(Handle, _logger, _engine);

            _tickTimer = new System.Windows.Forms.Timer { Interval = 250 };
            _tickTimer.Tick += OnStateTick;
            _tickTimer.Start();

            _heartbeatTimer = new System.Windows.Forms.Timer { Interval = 60000 };
            _heartbeatTimer.Tick += OnHeartbeatTick;
            _heartbeatTimer.Start();

            ExecutePolicyAction(_engine.Arm(NowMonotonicSec()), NowMonotonicSec());
        }

        private void CreatePowerRequest()
        {
            var ctx = new NativeMethods.POWER_REQUEST_CONTEXT
            {
                Version = NativeMethods.POWER_REQUEST_CONTEXT_VERSION,
                Flags = NativeMethods.POWER_REQUEST_CONTEXT_SIMPLE_STRING,
                SimpleReasonString = "Sleep-In-One-Hour guard active"
            };
            _powerRequestHandle = NativeMethods.PowerCreateRequest(ref ctx);
            if (_powerRequestHandle == IntPtr.Zero || _powerRequestHandle == new IntPtr(-1))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "PowerCreateRequest failed.");
            }
        }

        private void AcquireSystemRequired(string reason)
        {
            if (_powerRequestHandle == IntPtr.Zero || _powerRequestActive) return;
            if (!NativeMethods.PowerSetRequest(_powerRequestHandle, NativeMethods.PowerRequestType.PowerRequestSystemRequired))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "PowerSetRequest(SystemRequired) failed.");
            }
            _powerRequestActive = true;
            _logger.Info("PowerRequestSystemRequired acquired: " + reason);
        }

        private void ReleaseSystemRequired(string reason)
        {
            if (_powerRequestHandle == IntPtr.Zero || !_powerRequestActive) return;
            if (!NativeMethods.PowerClearRequest(_powerRequestHandle, NativeMethods.PowerRequestType.PowerRequestSystemRequired))
            {
                _logger.Warn("PowerClearRequest failed (err=" + Marshal.GetLastWin32Error() + "): " + reason);
            }
            _powerRequestActive = false;
            _logger.Info("PowerRequestSystemRequired released: " + reason);
        }

        private void RegisterRawInput()
        {
            var devices = new NativeMethods.RAWINPUTDEVICE[2];
            devices[0] = new NativeMethods.RAWINPUTDEVICE
            {
                usUsagePage = 0x01,
                usUsage = 0x06,
                dwFlags = NativeMethods.RIDEV_INPUTSINK,
                hwndTarget = Handle
            };
            devices[1] = new NativeMethods.RAWINPUTDEVICE
            {
                usUsagePage = 0x01,
                usUsage = 0x02,
                dwFlags = NativeMethods.RIDEV_INPUTSINK,
                hwndTarget = Handle
            };

            if (!NativeMethods.RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf(typeof(NativeMethods.RAWINPUTDEVICE))))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "RegisterRawInputDevices failed.");
            }
            _rawInputRegistered = true;
            _logger.Info("Raw Input registered (keyboard + mouse, RIDEV_INPUTSINK).");
        }

        private void RegisterDisplayNotifications()
        {
            _powerNotifyHandle = NativeMethods.RegisterPowerSettingNotification(
                Handle,
                ref NativeMethods.GUID_SESSION_DISPLAY_STATUS,
                NativeMethods.DEVICE_NOTIFY_WINDOW_HANDLE);

            if (_powerNotifyHandle == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "RegisterPowerSettingNotification(GUID_SESSION_DISPLAY_STATUS) failed.");
            }
            _logger.Info("Display power setting notification registered.");
        }

        private void RegisterEmergencyHotKey()
        {
            _hotKeyRegistered = NativeMethods.RegisterHotKey(
                Handle,
                EMERGENCY_HOTKEY_ID,
                NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_NOREPEAT,
                NativeMethods.VK_F12);

            if (_hotKeyRegistered)
            {
                _logger.Info("Emergency cancel hotkey registered: Ctrl+Alt+F12.");
            }
            else
            {
                _logger.Warn("Emergency cancel hotkey (Ctrl+Alt+F12) registration failed (err=" + Marshal.GetLastWin32Error() + ").");
            }
        }

        private void RegisterCancelChannel()
        {
            if (string.IsNullOrEmpty(_options.CancelEventName)) return;

            var sec = new EventWaitHandleSecurity();
            var currentUser = WindowsIdentity.GetCurrent().User;
            if (currentUser != null)
            {
                sec.AddAccessRule(new EventWaitHandleAccessRule(
                    currentUser,
                    EventWaitHandleRights.Modify | EventWaitHandleRights.Synchronize,
                    AccessControlType.Allow));
            }
            sec.AddAccessRule(new EventWaitHandleAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                EventWaitHandleRights.FullControl,
                AccessControlType.Allow));

            bool createdNew;
            _cancelEvent = new EventWaitHandle(false, EventResetMode.ManualReset, _options.CancelEventName, out createdNew, sec);
            _cancelWaitHandle = ThreadPool.RegisterWaitForSingleObject(
                _cancelEvent,
                (state, timedOut) =>
                {
                    if (!timedOut)
                    {
                        RequestExternalCancel("Named cancel event signaled");
                    }
                },
                null,
                -1,
                true);
        }

        private void RegisterConsoleCloseHandler()
        {
            _consoleCtrlHandler = ctrlType =>
            {
                RequestExternalCancel("Console control event " + ctrlType);
                return true;
            };
            NativeMethods.SetConsoleCtrlHandler(_consoleCtrlHandler, true);
        }

        public void RequestExternalCancel(string reason)
        {
            if (_cts.IsCancellationRequested) return;
            _cts.Cancel();
            PostToUi(() =>
            {
                ExecutePolicyAction(_engine.TriggerTerminalExit(reason), NowMonotonicSec());
            });
        }

        private void OnHeartbeatTick(object sender, EventArgs e)
        {
            _logger.Info(string.Format(
                "Heartbeat: state={0}, gen={1}, observed={2}, kbd={3}, move={4}, click={5}, wheel={6}, ignoredInjected={7}",
                _engine.State, _engine.PolicyGeneration, _observedDisplayStatus,
                _keyboardEventCount, _mouseMotionCount, _mouseClickCount, _mouseWheelCount, _injectedIgnoredCount));
            _logger.Flush();
        }

        private void OnStateTick(object sender, EventArgs e)
        {
            if (_cts.IsCancellationRequested || _engine.IsTerminal) return;

            double now = NowMonotonicSec();
            var action = _engine.OnTick(now);
            ExecutePolicyAction(action, now);

            if (!_engine.IsTerminal &&
                (_engine.State == GuardState.CountdownDark || _engine.State == GuardState.NetworkAwakeDark || _engine.State == GuardState.ObservingAmbiguousWake) &&
                _observedDisplayStatus != ObservedDisplayStatus.Off &&
                (now - _lastOffDispatchSec) * 1000.0 >= _options.DisplayFallbackIntervalMs)
            {
                ScheduleDisplayOff("Rate-limited fallback", now, false);
            }
        }

        private void ExecutePolicyAction(PolicyAction action, double nowSec)
        {
            if (action == null) return;
            if (!string.IsNullOrEmpty(action.Reason))
            {
                _logger.Info(string.Format("Policy [{0} gen={1}]: {2}", _engine.State, _engine.PolicyGeneration, action.Reason));
            }

            if (action.AcquireSystemRequired) AcquireSystemRequired(action.Reason);
            if (action.ReleaseSystemRequired) ReleaseSystemRequired(action.Reason);

            if (action.RequestDisplayOff && !_engine.IsTerminal)
            {
                ScheduleDisplayOff(action.Reason, nowSec, true);
            }

            if (action.BeginSuspend && !_cts.IsCancellationRequested)
            {
                DispatchSuspendAsync(_engine.PolicyGeneration, action.WakeGeneration);
            }

            if (action.ScheduleRetrySuspend && !_cts.IsCancellationRequested)
            {
                int retryGen = _engine.PolicyGeneration;
                int wakeGen = _engine.WakeGeneration;
                int delayMs = action.RetryBackoffMs;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    Thread.Sleep(delayMs);
                    if (_cts.IsCancellationRequested) return;
                    PostToUi(() =>
                    {
                        if (!_engine.IsTerminal && _engine.PolicyGeneration == retryGen)
                        {
                            DispatchSuspendAsync(retryGen, wakeGen);
                        }
                    });
                });
            }

            if (action.QueryLastWake && !_cts.IsCancellationRequested)
            {
                int wakeGen = action.WakeGeneration;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    string rawOutput = QueryLastWakeBounded(3000);
                    var kind = WakeClassifier.ClassifyOutput(rawOutput, _options.AllowedKeyboardPatterns, _options.AllowedNetworkPatterns);
                    PostToUi(() =>
                    {
                        _logger.Info(string.Format("Wake source classified={0} (wakeGen={1}). Raw /lastwake: {2}",
                            kind, wakeGen, (rawOutput ?? "").Replace("\r", " ").Replace("\n", " | ")));
                        ExecutePolicyAction(_engine.OnWakeClassified(kind, wakeGen, NowMonotonicSec()), NowMonotonicSec());
                    });
                });
            }

            if (action.ExitGuard)
            {
                _cts.Cancel();
                if (_tickTimer != null) _tickTimer.Stop();
                if (_heartbeatTimer != null) _heartbeatTimer.Stop();
                if (_displayDispatcher != null && action.RequestFinalDisplayOn)
                {
                    _displayDispatcher.QuiesceAndSendFinalOn();
                }
                _engine.MarkExited();
                Close();
            }
        }

        private void ScheduleDisplayOff(string reason, double nowSec, bool force)
        {
            if (_displayDispatcher == null || _engine.IsTerminal) return;
            if (!force && (nowSec - _lastOffDispatchSec) < 0.5) return;
            _lastOffDispatchSec = nowSec;
            _logger.Debug(string.Format("Display request -> OFF gen={0} ({1})", _engine.PolicyGeneration, reason));
            _displayDispatcher.RequestOff(_engine.PolicyGeneration);
        }

        private void DispatchSuspendAsync(int expectedGen, int wakeGen)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(150);
                if (_cts.IsCancellationRequested) return;

                _logger.Info(string.Format("Calling SetSuspendState(hibernate=false, force=false, disableWakeEvents=false) gen={0} wakeGen={1}", expectedGen, wakeGen));
                _logger.Flush();

                bool ok = NativeMethods.SetSuspendState(false, false, false);
                int err = ok ? 0 : Marshal.GetLastWin32Error();

                PostToUi(() =>
                {
                    ExecutePolicyAction(_engine.OnSuspendReturned(ok, err, expectedGen, wakeGen, NowMonotonicSec()), NowMonotonicSec());
                });
            });
        }

        private string QueryLastWakeBounded(int timeoutMs)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, "powercfg.exe"),
                    Arguments = "/lastwake",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                var sb = new StringBuilder();
                using (var p = new Process { StartInfo = psi })
                {
                    p.OutputDataReceived += (s, ev) => { if (ev.Data != null) lock (sb) sb.AppendLine(ev.Data); };
                    p.ErrorDataReceived += (s, ev) => { if (ev.Data != null) lock (sb) sb.AppendLine(ev.Data); };
                    p.Start();
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    if (!p.WaitForExit(timeoutMs))
                    {
                        _logger.Warn("powercfg /lastwake exceeded timeout; terminating query process.");
                        try { p.Kill(); } catch { }
                    }
                    else
                    {
                        p.WaitForExit();
                    }
                }
                lock (sb) { return sb.ToString(); }
            }
            catch (Exception ex)
            {
                _logger.Warn("powercfg /lastwake failed: " + ex.Message);
                return "";
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == NativeMethods.WM_INPUT)
            {
                HandleRawInput(m.LParam);
            }
            else if (m.Msg == NativeMethods.WM_POWERBROADCAST)
            {
                HandlePowerBroadcast(m.WParam.ToInt32(), m.LParam);
            }
            else if (m.Msg == NativeMethods.WM_HOTKEY && m.WParam.ToInt32() == EMERGENCY_HOTKEY_ID)
            {
                ExecutePolicyAction(_engine.TriggerTerminalExit("Emergency hotkey Ctrl+Alt+F12 pressed"), NowMonotonicSec());
            }

            base.WndProc(ref m);
        }

        private void HandleRawInput(IntPtr hRawInput)
        {
            if (_engine.IsTerminal) return;

            uint size = 0;
            uint headerSize = (uint)Marshal.SizeOf(typeof(NativeMethods.RAWINPUTHEADER));
            if (NativeMethods.GetRawInputData(hRawInput, NativeMethods.RID_INPUT, IntPtr.Zero, ref size, headerSize) != 0 || size == 0)
            {
                return;
            }

            IntPtr buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (NativeMethods.GetRawInputData(hRawInput, NativeMethods.RID_INPUT, buffer, ref size, headerSize) != size)
                {
                    return;
                }

                var raw = Marshal.PtrToStructure<NativeMethods.RAWINPUT>(buffer);
                if (raw.header.hDevice == IntPtr.Zero)
                {
                    _injectedIgnoredCount++;
                    return;
                }

                double now = NowMonotonicSec();

                if (raw.header.dwType == NativeMethods.RIM_TYPEKEYBOARD)
                {
                    bool isBreak = (raw.data.keyboard.Flags & NativeMethods.RI_KEY_BREAK) != 0;
                    uint msg = raw.data.keyboard.Message;
                    if (!isBreak && (msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN))
                    {
                        _keyboardEventCount++;
                        ExecutePolicyAction(_engine.OnPhysicalKeyboard(now), now);
                    }
                }
                else if (raw.header.dwType == NativeMethods.RIM_TYPEMOUSE)
                {
                    ushort bf = raw.data.mouse.usButtonFlags;
                    MouseActivityKind kind = MouseActivityKind.None;
                    if ((bf & (NativeMethods.RI_MOUSE_WHEEL | NativeMethods.RI_MOUSE_HWHEEL)) != 0)
                    {
                        kind = MouseActivityKind.Wheel;
                        _mouseWheelCount++;
                    }
                    else if ((bf & NativeMethods.RI_MOUSE_BUTTON_MASK) != 0)
                    {
                        kind = MouseActivityKind.Click;
                        _mouseClickCount++;
                    }
                    else if (raw.data.mouse.lLastX != 0 || raw.data.mouse.lLastY != 0)
                    {
                        kind = MouseActivityKind.Motion;
                        _mouseMotionCount++;
                    }

                    if (kind != MouseActivityKind.None)
                    {
                        ExecutePolicyAction(_engine.OnPhysicalMouse(now, kind), now);
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private void HandlePowerBroadcast(int eventType, IntPtr lParam)
        {
            double now = NowMonotonicSec();
            if (eventType == NativeMethods.PBT_APMSUSPEND)
            {
                _logger.Info("WM_POWERBROADCAST: PBT_APMSUSPEND");
                ExecutePolicyAction(_engine.OnPowerBroadcastSuspend(), now);
            }
            else if (eventType == NativeMethods.PBT_APMRESUMEAUTOMATIC)
            {
                _logger.Info("WM_POWERBROADCAST: PBT_APMRESUMEAUTOMATIC");
                ExecutePolicyAction(_engine.OnPowerBroadcastResume(eventType, now), now);
            }
            else if (eventType == NativeMethods.PBT_APMRESUMESUSPEND)
            {
                _logger.Info("WM_POWERBROADCAST: PBT_APMRESUMESUSPEND");
                ExecutePolicyAction(_engine.OnPowerBroadcastResume(eventType, now), now);
            }
            else if (eventType == NativeMethods.PBT_POWERSETTINGCHANGE && lParam != IntPtr.Zero)
            {
                var setting = Marshal.PtrToStructure<NativeMethods.POWERBROADCAST_SETTING>(lParam);
                if (setting.PowerSetting == NativeMethods.GUID_SESSION_DISPLAY_STATUS && setting.DataLength >= 1)
                {
                    var status = Enum.IsDefined(typeof(ObservedDisplayStatus), (int)setting.Data)
                        ? (ObservedDisplayStatus)setting.Data
                        : ObservedDisplayStatus.Unknown;

                    _observedDisplayStatus = status;
                    _logger.Info("Observed session display status: " + status);
                    ExecutePolicyAction(_engine.OnObservedDisplayChanged(status, now), now);
                }
            }
        }

        private void PostToUi(Action action)
        {
            try
            {
                if (IsHandleCreated && !IsDisposed)
                {
                    BeginInvoke(action);
                }
            }
            catch { }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            DisposeGuardResources();
            base.OnFormClosed(e);
        }

        private void DisposeGuardResources()
        {
            if (_engine.State == GuardState.Exited && _tickTimer == null && _displayDispatcher == null)
            {
                return;
            }
            _cts.Cancel();

            if (_tickTimer != null) { _tickTimer.Stop(); _tickTimer.Dispose(); _tickTimer = null; }
            if (_heartbeatTimer != null) { _heartbeatTimer.Stop(); _heartbeatTimer.Dispose(); _heartbeatTimer = null; }

            if (_hotKeyRegistered)
            {
                try { NativeMethods.UnregisterHotKey(Handle, EMERGENCY_HOTKEY_ID); } catch { }
                _hotKeyRegistered = false;
            }

            if (_cancelWaitHandle != null) { _cancelWaitHandle.Unregister(null); _cancelWaitHandle = null; }
            if (_cancelEvent != null) { _cancelEvent.Dispose(); _cancelEvent = null; }

            if (_consoleCtrlHandler != null)
            {
                try { NativeMethods.SetConsoleCtrlHandler(_consoleCtrlHandler, false); } catch { }
                _consoleCtrlHandler = null;
            }

            if (_rawInputRegistered)
            {
                var remove = new NativeMethods.RAWINPUTDEVICE[2];
                remove[0] = new NativeMethods.RAWINPUTDEVICE { usUsagePage = 0x01, usUsage = 0x06, dwFlags = NativeMethods.RIDEV_REMOVE, hwndTarget = IntPtr.Zero };
                remove[1] = new NativeMethods.RAWINPUTDEVICE { usUsagePage = 0x01, usUsage = 0x02, dwFlags = NativeMethods.RIDEV_REMOVE, hwndTarget = IntPtr.Zero };
                NativeMethods.RegisterRawInputDevices(remove, 2, (uint)Marshal.SizeOf(typeof(NativeMethods.RAWINPUTDEVICE)));
                _rawInputRegistered = false;
            }

            if (_powerNotifyHandle != IntPtr.Zero)
            {
                NativeMethods.UnregisterPowerSettingNotification(_powerNotifyHandle);
                _powerNotifyHandle = IntPtr.Zero;
            }

            ReleaseSystemRequired("Guard disposal");
            if (_powerRequestHandle != IntPtr.Zero)
            {
                NativeMethods.CloseHandle(_powerRequestHandle);
                _powerRequestHandle = IntPtr.Zero;
            }

            if (_displayDispatcher != null)
            {
                _displayDispatcher.QuiesceAndSendFinalOn();
                _displayDispatcher.Dispose();
                _displayDispatcher = null;
            }

            _engine.MarkExited();
            _logger.Info("Guard resources disposed and final displays-on issued.");
            _logger.Flush();
        }
    }

    public static class GuardRunner
    {
        public static void Run(GuardOptions options, SessionLogger logger)
        {
            Application.EnableVisualStyles();
            using (var form = new SleepGuardForm(options, logger))
            {
                Application.Run(form);
            }
        }
    }
}
