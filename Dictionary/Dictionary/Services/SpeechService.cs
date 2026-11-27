using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace DictionaryApp.Services
{
    /// <summary>
    /// Zero-dependency offline English speech synthesis via Windows built-in SAPI.SpVoice.
    /// Runs on a dedicated lazy-started background STA thread with a Win32 Dispatcher message loop
    /// so COM apartment rules and SVSFlagsAsync notifications are strictly respected without ever blocking UI.
    /// </summary>
    public static class SpeechService
    {
        private const int SvsFlagsAsync = 1;
        private const int SvsfPurgeBeforeSpeak = 2;
        private const int SvsfIsNotXml = 16;

        private static readonly Lock InitLock = new();
        private static Dispatcher? _staDispatcher;
        private static object? _voice;
        private static bool _comUnsupported;
        private static string? _latestPendingText;

        public static void Speak(string? text)
        {
            if (string.IsNullOrWhiteSpace(text) || _comUnsupported)
            {
                return;
            }

            string trimmed = text.Trim();
            if (trimmed.Length > 120)
            {
                trimmed = trimmed[..120];
            }

            Interlocked.Exchange(ref _latestPendingText, trimmed);

            Dispatcher? dispatcher = EnsureStaDispatcher();
            dispatcher?.BeginInvoke(ProcessPendingSpeak, DispatcherPriority.Normal);
        }

        private static Dispatcher? EnsureStaDispatcher()
        {
            if (_comUnsupported)
            {
                return null;
            }

            if (_staDispatcher is { HasShutdownStarted: false } existing)
            {
                return existing;
            }

            lock (InitLock)
            {
                if (_comUnsupported)
                {
                    return null;
                }

                if (_staDispatcher is { HasShutdownStarted: false } current)
                {
                    return current;
                }

                if (Type.GetTypeFromProgID("SAPI.SpVoice") is null)
                {
                    _comUnsupported = true;
                    return null;
                }

                using var ready = new ManualResetEventSlim(false);
                Dispatcher? created = null;

                var thread = new Thread(() =>
                {
                    created = Dispatcher.CurrentDispatcher;
                    ready.Set();
                    Dispatcher.Run();
                })
                {
                    IsBackground = true,
                    Name = "DictionarySpeechSTA",
                };

                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                ready.Wait();

                _staDispatcher = created;
                return _staDispatcher;
            }
        }

        private static void ProcessPendingSpeak()
        {
            // Coalesce rapid consecutive requests so only the latest requested word is spoken.
            string? word = Interlocked.Exchange(ref _latestPendingText, null);
            if (string.IsNullOrWhiteSpace(word) || _comUnsupported)
            {
                return;
            }

            try
            {
                if (_voice is null)
                {
                    Type? voiceType = Type.GetTypeFromProgID("SAPI.SpVoice");
                    if (voiceType is null)
                    {
                        _comUnsupported = true;
                        return;
                    }

                    _voice = Activator.CreateInstance(voiceType);
                    if (_voice is null)
                    {
                        return;
                    }

                    TrySelectEnglishVoice(_voice);
                }

                _voice.GetType().InvokeMember(
                    "Speak",
                    BindingFlags.InvokeMethod,
                    binder: null,
                    target: _voice,
                    args: [word, SvsFlagsAsync | SvsfPurgeBeforeSpeak | SvsfIsNotXml]);
            }
            catch
            {
                // Transient audio device failure (e.g. RDP without audio redirection, unplugged headset, or device switch):
                // drop the cached SpVoice so the next click re-binds to the active default audio endpoint instead of
                // permanently disabling speech for the rest of the process lifetime.
                ReleaseComObject(_voice);
                _voice = null;
            }
        }

        private static void TrySelectEnglishVoice(object voice)
        {
            object? currentToken = null;
            try
            {
                Type vt = voice.GetType();
                currentToken = vt.InvokeMember("Voice", BindingFlags.GetProperty, null, voice, null);
                if (currentToken is not null)
                {
                    string? lang = currentToken.GetType().InvokeMember(
                        "GetAttribute",
                        BindingFlags.InvokeMethod,
                        null,
                        currentToken,
                        ["Language"]) as string;

                    // 409 = en-US, 809 = en-GB, c09 = en-AU, 1009 = en-CA
                    if (lang is not null &&
                        (lang.Contains("409", StringComparison.OrdinalIgnoreCase) ||
                         lang.Contains("809", StringComparison.OrdinalIgnoreCase) ||
                         lang.Contains("c09", StringComparison.OrdinalIgnoreCase) ||
                         lang.Contains("1009", StringComparison.OrdinalIgnoreCase)))
                    {
                        return;
                    }
                }

                // Default OS voice is non-English (e.g. Chinese 804); attempt to switch to en-US or en-GB if available.
                foreach (string filter in new[] { "Language=409", "Language=809" })
                {
                    object? tokens = null;
                    object? englishVoice = null;
                    try
                    {
                        tokens = vt.InvokeMember("GetVoices", BindingFlags.InvokeMethod, null, voice, [filter, string.Empty]);
                        if (tokens is null)
                        {
                            continue;
                        }

                        Type tt = tokens.GetType();
                        int count = (int)(tt.InvokeMember("Count", BindingFlags.GetProperty, null, tokens, null) ?? 0);
                        if (count > 0)
                        {
                            englishVoice = tt.InvokeMember("Item", BindingFlags.InvokeMethod, null, tokens, [0]);
                            if (englishVoice is not null)
                            {
                                vt.InvokeMember("Voice", BindingFlags.SetProperty, null, voice, [englishVoice]);
                                return;
                            }
                        }
                    }
                    catch
                    {
                        // Ignore registry token enumeration errors (e.g. 0x80045039) and keep default voice.
                    }
                    finally
                    {
                        ReleaseComObject(englishVoice);
                        ReleaseComObject(tokens);
                    }
                }
            }
            catch
            {
            }
            finally
            {
                ReleaseComObject(currentToken);
            }
        }

        private static void ReleaseComObject(object? comObj)
        {
            if (comObj is not null && Marshal.IsComObject(comObj))
            {
                try
                {
                    Marshal.FinalReleaseComObject(comObj);
                }
                catch
                {
                }
            }
        }
    }
}
