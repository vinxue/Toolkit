using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace DictionaryApp.Services
{
    public sealed class GlobalHotkeyManager : IDisposable
    {
        private const int WmHotkey = 0x0312;
        private const int ToggleHotkeyId = 0x1001;
        private const int SelectionHotkeyId = 0x1002;

        private const uint ModAlt = 0x0001;
        private const uint ModControl = 0x0002;
        private const uint ModShift = 0x0004;
        private const uint ModWin = 0x0008;
        private const uint ModNoRepeat = 0x4000;

        private readonly IntPtr _hwnd;
        private readonly HwndSource _source;
        private bool _disposed;

        public bool IsToggleRegistered { get; private set; }
        public bool IsSelectionRegistered { get; private set; }

        public event Action? TogglePressed;
        public event Action? SelectionPressed;

        public GlobalHotkeyManager(Window owner)
        {
            _hwnd = new WindowInteropHelper(owner).EnsureHandle();
            _source = HwndSource.FromHwnd(_hwnd)!;
            _source.AddHook(WndProc);
        }

        public (bool ToggleOk, bool SelectionOk) ApplyBindings(HotkeyBinding toggle, HotkeyBinding selection)
        {
            UnregisterAll();

            bool toggleOk = !toggle.IsEnabled || TryRegister(ToggleHotkeyId, toggle);
            IsToggleRegistered = toggle.IsEnabled && toggleOk;

            // Avoid registering identical combinations twice.
            bool sameCombo = toggle.IsEnabled && selection.IsEnabled
                && toggle.Modifiers == selection.Modifiers
                && toggle.Key == selection.Key;

            bool selectionOk = !selection.IsEnabled || (!sameCombo && TryRegister(SelectionHotkeyId, selection));
            IsSelectionRegistered = selection.IsEnabled && selectionOk;

            return (toggleOk, selectionOk);
        }

        public void UnregisterAll()
        {
            if (IsToggleRegistered)
            {
                UnregisterHotKey(_hwnd, ToggleHotkeyId);
                IsToggleRegistered = false;
            }

            if (IsSelectionRegistered)
            {
                UnregisterHotKey(_hwnd, SelectionHotkeyId);
                IsSelectionRegistered = false;
            }
        }

        private bool TryRegister(int id, HotkeyBinding binding)
        {
            uint fsModifiers = ModNoRepeat;
            if (binding.Modifiers.HasFlag(ModifierKeys.Alt)) fsModifiers |= ModAlt;
            if (binding.Modifiers.HasFlag(ModifierKeys.Control)) fsModifiers |= ModControl;
            if (binding.Modifiers.HasFlag(ModifierKeys.Shift)) fsModifiers |= ModShift;
            if (binding.Modifiers.HasFlag(ModifierKeys.Windows)) fsModifiers |= ModWin;

            uint vk = (uint)KeyInterop.VirtualKeyFromKey(binding.Key);
            return vk != 0 && RegisterHotKey(_hwnd, id, fsModifiers, vk);
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WmHotkey)
            {
                int id = wParam.ToInt32();
                if (id == ToggleHotkeyId)
                {
                    TogglePressed?.Invoke();
                    handled = true;
                }
                else if (id == SelectionHotkeyId)
                {
                    SelectionPressed?.Invoke();
                    handled = true;
                }
            }

            return IntPtr.Zero;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            UnregisterAll();
            _source.RemoveHook(WndProc);
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    }
}
