using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace TopDock;

public enum TypingMode
{
    Invisible,
    Letters,
    Alphanumeric,
    Mixed
}

public sealed class BackgroundTyperService : IDisposable
{
    public const uint WM_KEYDOWN = 0x0100;
    public const uint WM_KEYUP = 0x0101;
    public const uint WM_CHAR = 0x0102;
    public const byte VK_SHIFT = 0x10;

    private const byte VkBack = 0x08;
    private const byte VkSpace = 0x20;
    private const uint MapvkVkToVsc = 0x0;
    private const double DefaultIntervalSeconds = 30;
    private const int DefaultBurstLength = 1;
    private const string LettersPool = "abcdefghijklmnopqrstuvwxyz";
    private const string AlphanumericPool = "abcdefghijklmnopqrstuvwxyz0123456789";

    private readonly object _gate = new();
    private readonly Random _random = new();
    private CancellationTokenSource? _cancellation;
    private Task? _typingLoop;
    private double _intervalSeconds = DefaultIntervalSeconds;
    private int _burstLength = DefaultBurstLength;
    private TypingMode _mode = TypingMode.Invisible;

    public BackgroundTyperService()
    {
        LoadConfig();
    }

    public bool IsEnabled { get; private set; }
    public event Action? StateChanged;

    public double IntervalSeconds
    {
        get => _intervalSeconds;
        set => _intervalSeconds = Math.Clamp(double.IsFinite(value) ? value : DefaultIntervalSeconds, 0.1, 86400);
    }

    public int BurstLength
    {
        get => _burstLength;
        set => _burstLength = Math.Clamp(value, 1, 100);
    }

    public TypingMode Mode
    {
        get => _mode;
        set
        {
            if (!Enum.IsDefined(value))
                throw new ArgumentOutOfRangeException(nameof(value), "Unknown typing mode.");
            if (_mode == value)
                return;

            _mode = value;
            StateChanged?.Invoke();
        }
    }

    public string ModeDescription => Mode switch
    {
        TypingMode.Invisible => "Invisible (Space + Backspace)",
        TypingMode.Letters => "Random letters (a–z)",
        TypingMode.Alphanumeric => "Random letters and digits (a–z, 0–9)",
        TypingMode.Mixed => "Random printable ASCII",
        _ => Mode.ToString()
    };

    public string IntervalDescription => $"every {IntervalSeconds:0.#} seconds";

    public string BurstDescription => BurstLength == 1
        ? "1 keystroke per burst"
        : $"{BurstLength} keystrokes per burst";

    public bool Toggle()
    {
        if (IsEnabled)
        {
            Stop();
            return false;
        }

        return Start();
    }

    public bool Start()
    {
        lock (_gate)
        {
            if (IsEnabled)
                return true;

            // Refuse to start when the ICA display window cannot be located yet;
            // the caller can retry once the session is up.
            if (IcaEngineLocator.FindIcaDisplayHandle() == IntPtr.Zero)
                return false;

            var cancellation = new CancellationTokenSource();
            IsEnabled = true;
            _cancellation = cancellation;
            _typingLoop = Task.Run(() => RunTypingLoopAsync(cancellation.Token));
        }

        StateChanged?.Invoke();
        return true;
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (!IsEnabled)
                return;
            IsEnabled = false;
            _cancellation?.Cancel();
            _cancellation?.Dispose();
            _cancellation = null;
            _typingLoop = null;
        }

        StateChanged?.Invoke();
    }

    /// <summary>
    /// Posts a single keystroke to the target window using the Citrix Desktop Viewer
    /// lParam layout: keydown, optional WM_CHAR, keyup.
    /// </summary>
    public bool PostKeystroke(IntPtr hwnd, byte vk, char? charCode)
    {
        if (hwnd == IntPtr.Zero)
            return false;

        var keyDownLParam = MakeKeyDownLParam(vk);
        var keyUpLParam = MakeKeyUpLParam(vk);

        var posted = PostMessage(hwnd, WM_KEYDOWN, new IntPtr(vk), keyDownLParam);
        if (charCode is { } character)
            posted &= PostMessage(hwnd, WM_CHAR, new IntPtr(character), keyDownLParam);
        posted &= PostMessage(hwnd, WM_KEYUP, new IntPtr(vk), keyUpLParam);

        return posted;
    }

    private async Task RunTypingLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(IntervalSeconds), cancellationToken);

                var hwnd = IcaEngineLocator.FindIcaDisplayHandle();
                if (hwnd == IntPtr.Zero)
                    continue;

                await SendBurstAsync(hwnd, cancellationToken);
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
            IsEnabled = false;
            StateChanged?.Invoke();
        }
    }

    private async Task SendBurstAsync(IntPtr hwnd, CancellationToken cancellationToken)
    {
        var bursts = BurstLength;
        for (var i = 0; i < bursts; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (Mode == TypingMode.Invisible)
            {
                // Space then Backspace: keeps the input queue warm with zero net change.
                PostKeystroke(hwnd, VkSpace, ' ');
                PostKeystroke(hwnd, VkBack, '\b');
            }
            else
            {
                PostCharacter(hwnd, NextCharacter(Mode));
            }

            if (i + 1 < bursts)
                await Task.Delay(20, cancellationToken);
        }
    }

    private char NextCharacter(TypingMode mode) => mode switch
    {
        TypingMode.Letters => LettersPool[_random.Next(LettersPool.Length)],
        TypingMode.Alphanumeric => AlphanumericPool[_random.Next(AlphanumericPool.Length)],
        TypingMode.Mixed => (char)_random.Next(0x20, 0x7F),
        _ => 'a'
    };

    private bool PostCharacter(IntPtr hwnd, char character)
    {
        var keyScan = VkKeyScan(character);
        if (keyScan == -1)
            return false;

        var vk = (byte)(keyScan & 0xFF);
        var shiftState = (keyScan >> 8) & 0xFF;
        var needsShift = (shiftState & 0x01) != 0;

        if (needsShift)
            PostMessage(hwnd, WM_KEYDOWN, new IntPtr(VK_SHIFT), MakeKeyDownLParam(VK_SHIFT));

        var posted = PostKeystroke(hwnd, vk, character);

        if (needsShift)
            posted &= PostMessage(hwnd, WM_KEYUP, new IntPtr(VK_SHIFT), MakeKeyUpLParam(VK_SHIFT));

        return posted;
    }

    private static IntPtr MakeKeyDownLParam(byte vk)
    {
        var scanCode = MapVirtualKey(vk, MapvkVkToVsc) & 0xFF;
        const uint repeatCount = 1;
        var lParam = (scanCode << 16) | repeatCount;
        return new IntPtr((long)lParam);
    }

    private static IntPtr MakeKeyUpLParam(byte vk)
    {
        var scanCode = MapVirtualKey(vk, MapvkVkToVsc) & 0xFF;
        var lParam = (scanCode << 16) | 0xC0000001u;
        return new IntPtr((long)lParam);
    }

    private void LoadConfig()
    {
        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "VDIToolkit",
                "config.json");
            if (!File.Exists(path))
                return;

            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;

            if (root.TryGetProperty("typer_interval", out var intervalValue) &&
                intervalValue.ValueKind == JsonValueKind.Number &&
                intervalValue.TryGetDouble(out var interval))
            {
                IntervalSeconds = interval;
            }

            if (root.TryGetProperty("typer_mode", out var modeValue) &&
                modeValue.ValueKind == JsonValueKind.String)
            {
                var modeText = modeValue.GetString();
                if (!string.IsNullOrWhiteSpace(modeText) &&
                    Enum.TryParse<TypingMode>(modeText, ignoreCase: true, out var parsedMode) &&
                    Enum.IsDefined(parsedMode))
                {
                    Mode = parsedMode;
                }
            }

            if (root.TryGetProperty("typer_burst", out var burstValue) &&
                burstValue.ValueKind == JsonValueKind.Number &&
                burstValue.TryGetInt32(out var burst))
            {
                BurstLength = burst;
            }
        }
        catch { }
    }

    public void Dispose()
    {
        Stop();
        GC.SuppressFinalize(this);
    }

    [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
    private static extern uint MapVirtualKey(uint code, uint mapType);

    [DllImport("user32.dll", EntryPoint = "VkKeyScanW", CharSet = CharSet.Unicode)]
    private static extern short VkKeyScan(char character);
}
