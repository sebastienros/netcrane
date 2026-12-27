// Copyright (c) 2026 Zion Sati and NetWasm contributors (https://github.com/zion-sati/NetWasm).
// SPDX-License-Identifier: MIT

namespace System;

public static partial class Console
{
#if NETCRANE
    private static ConsoleColor s_backgroundColor = ConsoleColor.Black;
    private static ConsoleColor s_foregroundColor = ConsoleColor.Gray;
    private static bool s_cursorVisible = true;
    private static bool s_treatControlCAsInput;
    private static string s_title = string.Empty;
    private static ConsoleCancelEventHandler? s_cancelKeyPress;

    public static ConsoleColor BackgroundColor { get => s_backgroundColor; set => s_backgroundColor = value; }
    public static ConsoleColor ForegroundColor { get => s_foregroundColor; set => s_foregroundColor = value; }
    public static int BufferHeight { get => 24; set { } }
    public static int BufferWidth { get => 80; set { } }
    public static int CursorLeft { get => 0; set { } }
    public static int CursorTop { get => 0; set { } }
    public static int CursorSize { get => 100; set { } }
    public static bool CursorVisible { get => s_cursorVisible; set => s_cursorVisible = value; }
    public static string Title { get => s_title; set => s_title = value ?? string.Empty; }
    public static bool TreatControlCAsInput { get => s_treatControlCAsInput; set => s_treatControlCAsInput = value; }
    public static int WindowHeight { get => 24; set { } }
    public static int WindowWidth { get => 80; set { } }
    public static int WindowLeft { get => 0; set { } }
    public static int WindowTop { get => 0; set { } }
    public static bool CapsLock => false;
    public static bool NumberLock => false;
    public static bool KeyAvailable => false;
    public static int LargestWindowHeight => 24;
    public static int LargestWindowWidth => 80;
    public static void Beep() { }
    public static void Beep(int frequency, int duration) { }
    public static void Clear() { }
    public static void ResetColor() { s_foregroundColor = ConsoleColor.Gray; s_backgroundColor = ConsoleColor.Black; }
    public static void SetBufferSize(int width, int height) { }
    public static void SetCursorPosition(int left, int top) { }
    public static void SetWindowPosition(int left, int top) { }
    public static void SetWindowSize(int width, int height) { }
    public static void MoveBufferArea(int sourceLeft, int sourceTop, int sourceWidth, int sourceHeight, int targetLeft, int targetTop) { }
    public static void MoveBufferArea(int sourceLeft, int sourceTop, int sourceWidth, int sourceHeight, int targetLeft, int targetTop, char sourceChar, ConsoleColor sourceForeColor, ConsoleColor sourceBackColor) { }
    public static ConsoleKeyInfo ReadKey() => throw UnsupportedTerminal();
    public static ConsoleKeyInfo ReadKey(bool intercept) => throw UnsupportedTerminal();
    public static event ConsoleCancelEventHandler? CancelKeyPress
    {
        add => s_cancelKeyPress += value;
        remove => s_cancelKeyPress -= value;
    }
#else
    public static ConsoleColor BackgroundColor { get => throw UnsupportedTerminal(); set => throw UnsupportedTerminal(); }
    public static ConsoleColor ForegroundColor { get => throw UnsupportedTerminal(); set => throw UnsupportedTerminal(); }
    public static int BufferHeight { get => throw UnsupportedTerminal(); set => throw UnsupportedTerminal(); }
    public static int BufferWidth { get => throw UnsupportedTerminal(); set => throw UnsupportedTerminal(); }
    public static int CursorLeft { get => throw UnsupportedTerminal(); set => throw UnsupportedTerminal(); }
    public static int CursorTop { get => throw UnsupportedTerminal(); set => throw UnsupportedTerminal(); }
    public static int CursorSize { get => throw UnsupportedTerminal(); set => throw UnsupportedTerminal(); }
    public static bool CursorVisible { get => throw UnsupportedTerminal(); set => throw UnsupportedTerminal(); }
    public static string Title { get => throw UnsupportedTerminal(); set => throw UnsupportedTerminal(); }
    public static bool TreatControlCAsInput { get => throw UnsupportedTerminal(); set => throw UnsupportedTerminal(); }
    public static int WindowHeight { get => throw UnsupportedTerminal(); set => throw UnsupportedTerminal(); }
    public static int WindowWidth { get => throw UnsupportedTerminal(); set => throw UnsupportedTerminal(); }
    public static int WindowLeft { get => throw UnsupportedTerminal(); set => throw UnsupportedTerminal(); }
    public static int WindowTop { get => throw UnsupportedTerminal(); set => throw UnsupportedTerminal(); }
    public static bool CapsLock => throw UnsupportedTerminal();
    public static bool NumberLock => throw UnsupportedTerminal();
    public static bool KeyAvailable => throw UnsupportedTerminal();
    public static int LargestWindowHeight => throw UnsupportedTerminal();
    public static int LargestWindowWidth => throw UnsupportedTerminal();
    public static void Beep() => throw UnsupportedTerminal();
    public static void Beep(int frequency, int duration) => throw UnsupportedTerminal();
    public static void Clear() => throw UnsupportedTerminal();
    public static void ResetColor() => throw UnsupportedTerminal();
    public static void SetBufferSize(int width, int height) => throw UnsupportedTerminal();
    public static void SetCursorPosition(int left, int top) => throw UnsupportedTerminal();
    public static void SetWindowPosition(int left, int top) => throw UnsupportedTerminal();
    public static void SetWindowSize(int width, int height) => throw UnsupportedTerminal();
    public static void MoveBufferArea(int sourceLeft, int sourceTop, int sourceWidth, int sourceHeight, int targetLeft, int targetTop) => throw UnsupportedTerminal();
    public static void MoveBufferArea(int sourceLeft, int sourceTop, int sourceWidth, int sourceHeight, int targetLeft, int targetTop, char sourceChar, ConsoleColor sourceForeColor, ConsoleColor sourceBackColor) => throw UnsupportedTerminal();
    public static ConsoleKeyInfo ReadKey() => throw UnsupportedTerminal();
    public static ConsoleKeyInfo ReadKey(bool intercept) => throw UnsupportedTerminal();
    public static event ConsoleCancelEventHandler? CancelKeyPress
    {
        add => throw UnsupportedTerminal();
        remove => throw UnsupportedTerminal();
    }
#endif

    private static PlatformNotSupportedException UnsupportedTerminal() =>
        new("Interactive terminal control and keyboard events are not available on NetWasm.");
}
