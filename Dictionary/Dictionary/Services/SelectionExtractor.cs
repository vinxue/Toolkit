using System.Collections.Specialized;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;

namespace DictionaryApp.Services
{
    /// <summary>
    /// Extracts currently highlighted text from the active window by synthesizing a clean Ctrl+C
    /// and restoring the user's previous clipboard content (text, image, or file drop list) afterwards.
    /// </summary>
    public static class SelectionExtractor
    {
        private const uint InputKeyboard = 1;
        private const uint KeyEventKeyUp = 0x0002;

        private const ushort VkShift = 0x10;
        private const ushort VkControl = 0x11;
        private const ushort VkMenu = 0x12;
        private const ushort VkLShift = 0xA0;
        private const ushort VkRShift = 0xA1;
        private const ushort VkLControl = 0xA2;
        private const ushort VkRControl = 0xA3;
        private const ushort VkLMenu = 0xA4;
        private const ushort VkRMenu = 0xA5;
        private const ushort VkLWin = 0x5B;
        private const ushort VkRWin = 0x5C;
        private const ushort VkC = 0x43;

        private static int _capturing;

        private enum ClipboardKind
        {
            Empty,
            Text,
            Image,
            Files,
            OtherPreserve,
        }

        private readonly record struct ClipboardSnapshot(
            ClipboardKind Kind,
            string? Text = null,
            BitmapSource? Image = null,
            StringCollection? Files = null);

        public static async Task<string?> CaptureSelectedTextAsync()
        {
            if (Interlocked.CompareExchange(ref _capturing, 1, 0) != 0)
            {
                return null;
            }

            try
            {
                ClipboardSnapshot snapshot = await TakeClipboardSnapshotAsync();
                uint beforeSeq = GetClipboardSequenceNumber();

                // Release held hotkey modifiers (including left/right variants) so the target app sees a clean Ctrl+C.
                SendCtrlCSequence();

                uint currentSeq = beforeSeq;
                for (int i = 0; i < 18; i++)
                {
                    await Task.Delay(12);
                    currentSeq = GetClipboardSequenceNumber();
                    if (currentSeq != beforeSeq)
                    {
                        break;
                    }
                }

                if (currentSeq == beforeSeq)
                {
                    return null;
                }

                string? captured = await TryGetClipboardTextAsync();
                _ = RestoreClipboardLaterAsync(snapshot);

                return string.IsNullOrWhiteSpace(captured) ? null : captured;
            }
            finally
            {
                Interlocked.Exchange(ref _capturing, 0);
            }
        }

        private static async Task<ClipboardSnapshot> TakeClipboardSnapshotAsync()
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    if (Clipboard.ContainsText())
                    {
                        return new ClipboardSnapshot(ClipboardKind.Text, Text: Clipboard.GetText());
                    }

                    if (Clipboard.ContainsImage())
                    {
                        BitmapSource? img = Clipboard.GetImage();
                        if (img is { CanFreeze: true } && !img.IsFrozen)
                        {
                            img.Freeze();
                        }

                        return new ClipboardSnapshot(ClipboardKind.Image, Image: img);
                    }

                    if (Clipboard.ContainsFileDropList())
                    {
                        return new ClipboardSnapshot(ClipboardKind.Files, Files: Clipboard.GetFileDropList());
                    }

                    IDataObject? data = Clipboard.GetDataObject();
                    if (data is null || data.GetFormats().Length == 0)
                    {
                        return new ClipboardSnapshot(ClipboardKind.Empty);
                    }

                    return new ClipboardSnapshot(ClipboardKind.OtherPreserve);
                }
                catch (COMException)
                {
                    await Task.Delay(15);
                }
            }

            return new ClipboardSnapshot(ClipboardKind.OtherPreserve);
        }

        private static async Task RestoreClipboardLaterAsync(ClipboardSnapshot snapshot)
        {
            await Task.Delay(60);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    switch (snapshot.Kind)
                    {
                        case ClipboardKind.Text when snapshot.Text is not null:
                            Clipboard.SetDataObject(snapshot.Text, copy: true);
                            break;
                        case ClipboardKind.Image when snapshot.Image is not null:
                            Clipboard.SetImage(snapshot.Image);
                            break;
                        case ClipboardKind.Files when snapshot.Files is { Count: > 0 }:
                            Clipboard.SetFileDropList(snapshot.Files);
                            break;
                        case ClipboardKind.Empty:
                            Clipboard.Clear();
                            break;
                        case ClipboardKind.OtherPreserve:
                            break;
                    }

                    return;
                }
                catch (COMException)
                {
                    await Task.Delay(15);
                }
            }
        }

        private static async Task<string?> TryGetClipboardTextAsync()
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    return Clipboard.ContainsText() ? Clipboard.GetText() : null;
                }
                catch (COMException)
                {
                    await Task.Delay(15);
                }
            }

            return null;
        }

        private static void SendCtrlCSequence()
        {
            Span<Input> inputs =
            [
                CreateKeyInput(VkMenu, KeyEventKeyUp),
                CreateKeyInput(VkLMenu, KeyEventKeyUp),
                CreateKeyInput(VkRMenu, KeyEventKeyUp),
                CreateKeyInput(VkShift, KeyEventKeyUp),
                CreateKeyInput(VkLShift, KeyEventKeyUp),
                CreateKeyInput(VkRShift, KeyEventKeyUp),
                CreateKeyInput(VkLWin, KeyEventKeyUp),
                CreateKeyInput(VkRWin, KeyEventKeyUp),
                CreateKeyInput(VkLControl, KeyEventKeyUp),
                CreateKeyInput(VkRControl, KeyEventKeyUp),
                CreateKeyInput(VkControl, KeyEventKeyUp),
                CreateKeyInput(VkControl, 0),
                CreateKeyInput(VkC, 0),
                CreateKeyInput(VkC, KeyEventKeyUp),
                CreateKeyInput(VkControl, KeyEventKeyUp),
            ];

            SendInput((uint)inputs.Length, ref MemoryMarshal.GetReference(inputs), Marshal.SizeOf<Input>());
        }

        private static Input CreateKeyInput(ushort vk, uint flags) => new()
        {
            Type = InputKeyboard,
            Union = new InputUnion
            {
                Keyboard = new KeybdInput
                {
                    Vk = vk,
                    Flags = flags,
                },
            },
        };

        // Full Win32 INPUT union (including MouseInput) is required so sizeof(Input) == 40 on x64 Windows.
        [StructLayout(LayoutKind.Sequential)]
        private struct Input
        {
            public uint Type;
            public InputUnion Union;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MouseInput Mouse;
            [FieldOffset(0)] public KeybdInput Keyboard;
            [FieldOffset(0)] public HardwareInput Hardware;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MouseInput
        {
            public int Dx;
            public int Dy;
            public uint MouseData;
            public uint Flags;
            public uint Time;
            public IntPtr ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KeybdInput
        {
            public ushort Vk;
            public ushort Scan;
            public uint Flags;
            public uint Time;
            public IntPtr ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HardwareInput
        {
            public uint Msg;
            public ushort ParamL;
            public ushort ParamH;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, ref Input pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern uint GetClipboardSequenceNumber();
    }
}
