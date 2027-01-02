using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using CapsLockLite;

namespace CapsLockLite.Plugins.AutoSubtitle
{
    /// <summary>自动排版：只提供一个一键处理当前输入框的字幕排版动作。</summary>
    public sealed class AutoSubtitlePlugin : IPlugin
    {
        public string Id { get { return "com.capslocklite.autosubtitle"; } }
        public string Name { get { return "自动排版"; } }
        public string Version { get { return "1.2.4"; } }
        public string Author { get { return "CapsLock Lite 社区"; } }
        public string Description { get { return "一键字幕排版：将选中文本的标点符号替换为空格，然后按设置长度切分换行。"; } }

        public IPluginAction[] CreateActions()
        {
            return new IPluginAction[] { new FormatSubtitleAction() };
        }
    }

    internal sealed class FormatSubtitleAction : IPluginAction, IPluginActionPresentation
    {
        private static readonly object Gate = new object();
        private const uint VkC = 0x43;
        private const uint VkV = 0x56;
        private const int CopyAttemptWaitMs = 300;
        private const int CopyAttempts = 2;

        public string Id { get { return "format"; } }
        public string Category { get { return "自动排版"; } }
        public string Name { get { return "一键字幕排版"; } }
        public string Description { get { return "将当前选中的文字拆成短句列表：累计到「每行最短字数」后，在间隔处换行，不会强行切开。"; } }
        public ActionParamKind ParamKind { get { return ActionParamKind.Count; } }
        public string DefaultParam { get { return "20"; } }
        public bool Repeatable { get { return false; } }

        // The host Count editor and shortcut rows normally talk about repetition
        // counts. This action uses the number as a minimum line length, so describe
        // that meaning in both places without changing the stored value.
        public string ParamLabel { get { return "每行最短"; } }
        public string ParamUnit { get { return "字"; } }

        public string FormatSummary(string param)
        {
            int minimumLength;
            if (!TryParseMinimumLength(param, out minimumLength)) return null;
            return Name + " · 每行至少 " + minimumLength.ToString(CultureInfo.InvariantCulture) + " 字";
        }

        public void Execute(PluginContext context)
        {
            if (context == null) return;
            int minimumLength;
            if (!TryParseMinimumLength(context.Param, out minimumLength))
            {
                context.Error("每行最短字数应为 1 到 100 的整数，请修改该快捷键动作的数字参数后重试。原文未修改。");
                return;
            }
            if (!Monitor.TryEnter(Gate))
            {
                context.Report("自动排版正在运行，请稍候。");
                return;
            }
            try
            {
                Run(context, minimumLength);
            }
            catch (Exception ex)
            {
                try { context.Log("自动排版执行异常：" + ex.ToString()); } catch { }
                try { context.Error("字幕排版失败，请检查输入框原文；详情见 error.log。"); } catch { }
            }
            finally
            {
                Monitor.Exit(Gate);
            }
        }

        internal static bool TryParseMinimumLength(string raw, out int minimumLength)
        {
            minimumLength = SubtitleFormatter.DefaultMinimumLength;
            string value = raw == null ? "" : raw.Trim();
            if (value.Length == 0) return true;
            int parsed;
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out parsed)) return false;
            if (parsed < SubtitleFormatter.MinimumLength || parsed > SubtitleFormatter.MaximumLength) return false;
            minimumLength = parsed;
            return true;
        }

        private static void Run(PluginContext context, int minimumLength)
        {
            IntPtr foreground = NativeMethods.GetForegroundWindow();
            if (foreground == IntPtr.Zero)
            {
                context.Error("无法确定当前输入框，未做修改。");
                return;
            }

            // Work only on the caller's current selection. Never send Ctrl+A here:
            // the user chooses the range beforehand, and an empty selection must be
            // left completely untouched.
            // A single synthetic Ctrl+C can be missed by the target editor right
            // after a fresh selection (the first press is lost, the next one works).
            // Give each attempt a normal key hold, wait 300 ms for the copy to
            // land, and retry once before concluding that nothing is selected.
            bool copied = false;
            for (int attempt = 0; attempt < CopyAttempts; attempt++)
            {
                if (attempt > 0 && NativeMethods.GetForegroundWindow() != foreground)
                {
                    context.Error("焦点已切换，未读取或修改文字。");
                    return;
                }
                uint copySequence = NativeMethods.GetClipboardSequenceNumber();
                if (!NativeMethods.SendChord(VkC))
                {
                    context.Error("无法复制已选文字；原文未修改。");
                    return;
                }
                if (NativeMethods.WaitForClipboardChange(copySequence, CopyAttemptWaitMs))
                {
                    copied = true;
                    break;
                }
            }
            if (!copied)
            {
                // Standard edit controls leave the clipboard sequence untouched when
                // Ctrl+C has nothing selected. Treat that as a normal no-op, not an
                // error, and do not read or replace anything.
                context.Report("未检测到已选文字，未做修改。");
                return;
            }
            if (NativeMethods.GetForegroundWindow() != foreground)
            {
                context.Error("焦点已切换，未读取或修改文字。");
                return;
            }

            string raw;
            if (!ClipboardText.TryRead(out raw))
            {
                context.Error("剪贴板暂时不可用，无法读取输入框文字；原文未修改，请稍后重试。");
                return;
            }
            if (raw.Length == 0)
            {
                context.Report("当前输入框内没有文字，未做修改。");
                return;
            }

            SubtitleFormatResult formatted = SubtitleFormatter.Format(raw, minimumLength);
            if (!formatted.HasVisibleText)
            {
                context.Report("没有可排版的正文，未做修改。");
                return;
            }
            if (string.Equals(raw, formatted.Text, StringComparison.Ordinal))
            {
                context.Report("已是自动排版格式，无需修改。");
                return;
            }

            if (!ClipboardText.TryWrite(formatted.Text))
            {
                context.Error("剪贴板暂时被占用，无法写回结果；输入框原文未修改，请稍后重试。");
                return;
            }

            string readBack;
            if (!ClipboardText.TryRead(out readBack) || !string.Equals(readBack, formatted.Text, StringComparison.Ordinal))
            {
                context.Error("无法确认排版结果已写入剪贴板，输入框原文未修改，请重试。");
                return;
            }

            uint resultSequence = NativeMethods.GetClipboardSequenceNumber();
            if (NativeMethods.GetForegroundWindow() != foreground)
            {
                context.Error("焦点已切换，未自动粘贴；排版结果已复制到剪贴板。");
                return;
            }
            if (NativeMethods.GetClipboardSequenceNumber() != resultSequence)
            {
                context.Error("剪贴板在粘贴前被其它程序改写，未修改输入框，请重试。");
                return;
            }
            if (!NativeMethods.SendChord(VkV))
            {
                context.Error("排版完成，但自动粘贴失败；结果已复制到剪贴板，可手动粘贴。");
                return;
            }

            context.Report("字幕排版完成：" + formatted.Lines.Length.ToString(CultureInfo.InvariantCulture) + " 行（每行至少 " + minimumLength.ToString(CultureInfo.InvariantCulture) + " 字）");
        }
    }

    internal static class NativeMethods
    {
        private const uint InputKeyboard = 1;
        private const uint KeyEventKeyUp = 0x0002;
        private const uint VkControl = 0x11;
        // Some editors (Adobe text fields, IME-backed inputs) drop a synthetic
        // chord whose modifier and key events arrive with no hold time. Keep
        // each step down briefly, like a real key press.
        private const int ChordModifierHoldMs = 15;
        private const int ChordKeyHoldMs = 20;

        [StructLayout(LayoutKind.Sequential)]
        private struct MouseInput
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public UIntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KeyboardInput
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public UIntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HardwareInput
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MouseInput mi;
            [FieldOffset(0)] public KeyboardInput ki;
            [FieldOffset(0)] public HardwareInput hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Input
        {
            public uint type;
            public InputUnion U;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, Input[] pInputs, int cbSize);

        [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")]
        private static extern IntPtr GetForegroundWindowCore();

        [DllImport("user32.dll")]
        private static extern uint MapVirtualKey(uint uCode, uint uMapType);

        [DllImport("user32.dll", EntryPoint = "GetClipboardSequenceNumber")]
        private static extern uint GetClipboardSequenceNumberCore();

        private static Input KeyboardEvent(uint virtualKey, bool up)
        {
            Input input = new Input();
            input.type = InputKeyboard;
            input.U.ki.wVk = (ushort)virtualKey;
            input.U.ki.wScan = (ushort)(MapVirtualKey(virtualKey, 0) & 0xFFFF);
            input.U.ki.dwFlags = up ? KeyEventKeyUp : 0;
            input.U.ki.time = 0;
            input.U.ki.dwExtraInfo = UIntPtr.Zero;
            return input;
        }

        private static bool SendOne(Input input)
        {
            Input[] inputs = new Input[] { input };
            return SendInput(1, inputs, Marshal.SizeOf(typeof(Input))) == 1;
        }

        private static void ReleaseKey(uint virtualKey)
        {
            try { SendOne(KeyboardEvent(virtualKey, true)); }
            catch { }
        }

        internal static bool SendChord(uint virtualKey)
        {
            bool controlDown = false;
            bool keyDown = false;
            try
            {
                if (!SendOne(KeyboardEvent(VkControl, false))) return false;
                controlDown = true;
                Thread.Sleep(ChordModifierHoldMs);
                if (!SendOne(KeyboardEvent(virtualKey, false))) return false;
                keyDown = true;
                Thread.Sleep(ChordKeyHoldMs);
                if (!SendOne(KeyboardEvent(virtualKey, true))) return false;
                keyDown = false;
                Thread.Sleep(ChordModifierHoldMs);
                if (!SendOne(KeyboardEvent(VkControl, true))) return false;
                controlDown = false;
                return true;
            }
            finally
            {
                if (keyDown) ReleaseKey(virtualKey);
                if (controlDown) ReleaseKey(VkControl);
            }
        }

        internal static IntPtr GetForegroundWindow()
        {
            return GetForegroundWindowCore();
        }

        internal static uint GetClipboardSequenceNumber()
        {
            return GetClipboardSequenceNumberCore();
        }

        internal static bool WaitForClipboardChange(uint before, int timeoutMs)
        {
            Stopwatch watch = Stopwatch.StartNew();
            while (true)
            {
                if (GetClipboardSequenceNumber() != before) return true;
                if (watch.ElapsedMilliseconds >= timeoutMs) return false;
                Thread.Sleep(15);
            }
        }
    }

    internal static class ClipboardText
    {
        private const int RetryDelayMs = 25;

        internal static bool TryRead(out string text)
        {
            text = "";
            for (int attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    if (Clipboard.ContainsText(TextDataFormat.UnicodeText))
                    {
                        string unicode = Clipboard.GetText(TextDataFormat.UnicodeText);
                        text = unicode ?? "";
                        return true;
                    }
                    if (Clipboard.ContainsText(TextDataFormat.Text))
                    {
                        string ansi = Clipboard.GetText(TextDataFormat.Text);
                        text = ansi ?? "";
                    }
                    return true;
                }
                catch (ExternalException)
                {
                    if (attempt < 3) Thread.Sleep(RetryDelayMs);
                }
            }
            return false;
        }

        internal static bool TryWrite(string text)
        {
            for (int attempt = 0; attempt < 6; attempt++)
            {
                try
                {
                    Clipboard.SetText(text, TextDataFormat.UnicodeText);
                    return true;
                }
                catch (ExternalException)
                {
                    if (attempt < 5) Thread.Sleep(RetryDelayMs);
                }
            }
            return false;
        }
    }

    internal sealed class SubtitleFormatResult
    {
        private readonly string[] _lines;

        internal SubtitleFormatResult(string[] lines)
        {
            _lines = lines;
        }

        public string[] Lines { get { return _lines; } }
        public bool HasVisibleText { get { return _lines.Length > 0; } }
        public string Text { get { return string.Join("\r\n", _lines); } }
    }

    internal sealed class GraphemeToken
    {
        private readonly List<string> _units = new List<string>();

        internal int Width { get { return _units.Count; } }
        internal void Append(string cluster) { _units.Add(cluster); }

        internal string Slice(int start, int count)
        {
            StringBuilder part = new StringBuilder();
            int end = start + count;
            for (int i = start; i < end; i++) part.Append(_units[i]);
            return part.ToString();
        }
    }

    /// <summary>纯文本排版内核：不访问剪贴板、窗口、文件或宿主服务。</summary>
    internal static class SubtitleFormatter
    {
        internal const int DefaultMinimumLength = 20;
        internal const int MinimumLength = 1;
        internal const int MaximumLength = 100;
        private const int ZeroWidthJoiner = 0x200D;

        internal static SubtitleFormatResult Format(string input)
        {
            return Format(input, DefaultMinimumLength);
        }

        internal static SubtitleFormatResult Format(string input, int minimumLength)
        {
            if (minimumLength < MinimumLength || minimumLength > MaximumLength)
                throw new ArgumentOutOfRangeException("minimumLength", "每行最短字数必须在 1 到 100 之间。");

            // Tokenize turns whitespace and the recognised separator punctuation
            // into boundaries. Each token is therefore a complete phrase between
            // two possible wrap points; tokens themselves are never hard-sliced.
            List<GraphemeToken> tokens = Tokenize(input ?? "");
            List<string> lines = new List<string>();
            StringBuilder line = new StringBuilder();
            int lineWidth = 0;

            foreach (GraphemeToken token in tokens)
            {
                if (lineWidth > 0)
                {
                    line.Append(' ');
                    lineWidth += token.Width;
                }
                else
                {
                    lineWidth = token.Width;
                }
                line.Append(token.Slice(0, token.Width));

                // A token ends at a space or separator punctuation (or at the end
                // of the input). Only such a boundary may become a line break, and
                // only after the visible character count has reached the minimum.
                // A long unbroken sentence stays whole instead of being chopped
                // in the middle just to satisfy a line length.
                if (lineWidth >= minimumLength)
                {
                    lines.Add(line.ToString());
                    line.Length = 0;
                    lineWidth = 0;
                }
            }

            if (lineWidth > 0) lines.Add(line.ToString());
            return new SubtitleFormatResult(lines.ToArray());
        }

        private static List<GraphemeToken> Tokenize(string input)
        {
            List<GraphemeToken> tokens = new List<GraphemeToken>();
            GraphemeToken token = new GraphemeToken();
            StringBuilder cluster = new StringBuilder();
            bool previousWasJoiner = false;
            int regionalCount = 0;

            int index = 0;
            while (index < input.Length)
            {
                int codePoint = ReadCodePoint(input, index);
                int length = codePoint > 0xFFFF ? 2 : 1;

                if (IsSeparator(codePoint))
                {
                    AppendCluster(token, cluster);
                    if (token.Width > 0)
                    {
                        tokens.Add(token);
                        token = new GraphemeToken();
                    }
                    previousWasJoiner = false;
                    regionalCount = 0;
                    index += length;
                    continue;
                }

                UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(input, index);
                bool regional = IsRegionalIndicator(codePoint);
                bool extend = IsExtendingCodePoint(codePoint, category);
                bool joinToPrevious = cluster.Length > 0 &&
                    (extend || previousWasJoiner || (codePoint == ZeroWidthJoiner) ||
                     (regional && regionalCount == 1));

                if (!joinToPrevious)
                {
                    AppendCluster(token, cluster);
                    regionalCount = 0;
                }

                AppendCodePoint(cluster, codePoint);
                if (regional) regionalCount = joinToPrevious && regionalCount > 0 ? regionalCount + 1 : 1;
                previousWasJoiner = codePoint == ZeroWidthJoiner;
                index += length;
            }

            AppendCluster(token, cluster);
            if (token.Width > 0) tokens.Add(token);
            return tokens;
        }

        private static void AppendCluster(GraphemeToken token, StringBuilder cluster)
        {
            if (cluster.Length == 0) return;
            token.Append(cluster.ToString());
            cluster.Length = 0;
        }

        private static int ReadCodePoint(string text, int index)
        {
            char first = text[index];
            if (char.IsHighSurrogate(first) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
                return char.ConvertToUtf32(first, text[index + 1]);
            return first;
        }

        private static void AppendCodePoint(StringBuilder builder, int codePoint)
        {
            if (codePoint <= 0xFFFF) builder.Append((char)codePoint);
            else builder.Append(char.ConvertFromUtf32(codePoint));
        }

        private static bool IsSeparator(int codePoint)
        {
            // 白名单：句号、逗号、分号、感叹号、问号、省略号、破折号。其余标点属于正文。
            if (codePoint == 0x3002 || codePoint == 0xFF0C || codePoint == 0xFF1B ||
                codePoint == 0xFF01 || codePoint == 0xFF1F || codePoint == 0x2026 ||
                codePoint == 0x2014)
                return true;
            if (codePoint > 0xFFFF) return false;
            return char.IsWhiteSpace((char)codePoint);
        }

        private static bool IsExtendingCodePoint(int codePoint, UnicodeCategory category)
        {
            if (category == UnicodeCategory.NonSpacingMark ||
                category == UnicodeCategory.SpacingCombiningMark ||
                category == UnicodeCategory.EnclosingMark)
                return true;
            if (codePoint == 0x200C) return true;                       // ZWNJ
            if (codePoint >= 0x1F3FB && codePoint <= 0x1F3FF) return true; // emoji skin tone modifiers
            if (codePoint >= 0xE0020 && codePoint <= 0xE007F) return true; // emoji tag sequences
            return false;
        }

        private static bool IsRegionalIndicator(int codePoint)
        {
            return codePoint >= 0x1F1E6 && codePoint <= 0x1F1FF;
        }
    }
}
