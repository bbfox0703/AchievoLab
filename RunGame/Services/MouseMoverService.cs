using System;
using System.Runtime.InteropServices;
using System.Threading;
using CommonUtilities;

namespace RunGame.Services
{
    public partial class MouseMoverService : IDisposable
    {
        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetCursorPos(out POINT lpPoint);

        [LibraryImport("user32.dll", SetLastError = true)]
        private static unsafe partial uint SendInput(uint count, INPUT* inputs, int size);

        [LibraryImport("user32.dll")]
        private static partial IntPtr GetForegroundWindow();

        [LibraryImport("user32.dll")]
        private static partial uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        private const uint INPUT_MOUSE = 0;
        private const uint MOUSEEVENTF_MOVE = 0x0001;

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int Dx;
            public int Dy;
            public uint MouseData;
            public uint Flags;
            public uint Time;
            public nuint ExtraInfo;
        }

        // The native struct holds a union here; MOUSEINPUT is its largest member, so size and
        // offsets match.
        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint Type;
            public MOUSEINPUT Mouse;
        }

        /// <summary>Size passed to SendInput, which refuses the call when it is wrong.</summary>
        internal static unsafe int InputSize => sizeof(INPUT);

        private readonly System.Threading.Timer _timer;
        private bool _isEnabled;
        private bool _disposed = false;
        private POINT _lastMousePos;
        private bool _moveRight = true;
        private readonly IntPtr _windowHandle;

        public MouseMoverService(IntPtr windowHandle)
        {
            _windowHandle = windowHandle;

            // Move mouse every 30 seconds when enabled and window is in foreground
            _timer = new System.Threading.Timer(MoveMouse, null,
                Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

            AppLogger.LogDebug("MouseMoverService initialized");
        }

        public bool IsEnabled
        {
            get => _isEnabled;
            set
            {
                if (_isEnabled != value)
                {
                    _isEnabled = value;

                    if (_isEnabled)
                    {
                        // Get current mouse position as starting point
                        GetCursorPos(out _lastMousePos);

                        // Start the timer
                        _timer.Change(TimeSpan.FromSeconds(30),
                                     TimeSpan.FromSeconds(30));

                        AppLogger.LogDebug("Mouse auto-movement enabled");
                    }
                    else
                    {
                        // Stop the timer
                        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                        AppLogger.LogDebug("Mouse auto-movement disabled");
                    }
                }
            }
        }

        private void MoveMouse(object? state)
        {
            try
            {
                if (!_isEnabled) return;

                // Check if our window is in the foreground
                var foregroundWindow = GetForegroundWindow();
                if (foregroundWindow != _windowHandle)
                {
                    AppLogger.LogDebug("Window not in foreground, skipping mouse movement");
                    return;
                }

                // Get current cursor position
                GetCursorPos(out var currentPos);

                // If the cursor has moved since last run, update and exit
                if (currentPos.X != _lastMousePos.X || currentPos.Y != _lastMousePos.Y)
                {
                    _lastMousePos = currentPos;
                    return;
                }

                int moveDistance = 5;
                int direction = _moveRight ? 1 : -1;

                // SendInput rather than SetCursorPos: only injected input counts as user activity
                // for Windows' idle detection.
                for (int i = 1; i <= moveDistance; i++)
                {
                    if (!SendRelativeMove(direction))
                    {
                        AppLogger.LogDebug($"SendInput was refused (error {Marshal.GetLastPInvokeError()})");
                        break;
                    }
                    Thread.Sleep(15);
                }

                // Toggle direction for next call
                _moveRight = !_moveRight;

                // Pointer speed settings and screen edges decide where the cursor really ends up. A
                // guess would look like a move by the user next time and skip that nudge.
                GetCursorPos(out _lastMousePos);

                AppLogger.LogDebug($"Auto-moved mouse: {currentPos.X},{currentPos.Y} -> {_lastMousePos.X},{_lastMousePos.Y}");
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Error in MoveMouse: {ex.Message}");
            }
        }

        private static unsafe bool SendRelativeMove(int dx)
        {
            var input = new INPUT { Type = INPUT_MOUSE, Mouse = new MOUSEINPUT { Dx = dx, Flags = MOUSEEVENTF_MOVE } };
            return SendInput(1, &input, InputSize) == 1;
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                IsEnabled = false;
                _timer?.Dispose();
                _disposed = true;
                AppLogger.LogDebug("MouseMoverService disposed");
            }
        }
    }
}
