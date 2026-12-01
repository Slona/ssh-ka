using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Iciclecreek.Terminal;
using SshKa.App.Storage;

namespace SshKa.App.Views;

/// <summary>Создание и настройка терминалов: шрифт, отступ от края, копирование выделенного, вставка.</summary>
public static class TerminalFactory
{
    private static readonly IBrush Back = new SolidColorBrush(Color.Parse("#0C0C0C"));

    /// <param name="process">Локальная программа; пустая строка — терминал без своего процесса (SSH, Telnet).</param>
    public static TerminalControl Create(string process = "")
    {
        var terminal = new TerminalControl
        {
            Background = Back,
            // Контрол сам запускает локальную программу (по умолчанию cmd.exe) сразу, как появится на экране.
            // Для SSH и Telnet это лишний процесс, поэтому пустая строка; для Local запуск делает сам контрол.
            Process = process,
            // над окном терминала указатель мыши — текстовый (I-beam), так удобнее выделять
            Cursor = new Cursor(StandardCursorType.Ibeam),
            // курсор-маркер, как в MobaXterm: блок без мигания
            CursorStyle = XTerm.Common.CursorStyle.Block,
            CursorBlink = false,
        };
        ApplySettings(terminal);

        // как в PuTTY: выделил мышью — текст уже в буфере обмена
        terminal.AddHandler(InputElement.PointerReleasedEvent, OnPointerReleased,
            RoutingStrategies.Bubble | RoutingStrategies.Tunnel, handledEventsToo: true);
        // правая кнопка вставляет из буфера обмена, как в PuTTY
        terminal.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel);
        // Esc контрол отправляет в формате win32-input-mode (CSI 27;0;27;1;32;1_), которого сервер не понимает: в vi вместо
        // выхода из режима вставки появлялись символы "__". Отправляем обычный ESC сами.
        terminal.AddHandler(InputElement.KeyDownEvent, OnEscapeKey, RoutingStrategies.Tunnel);
        // ввод с клавиатуры возвращает экран вниз, если пользователь прокрутил историю вверх
        terminal.AddHandler(InputElement.KeyDownEvent, OnKeyScrollToBottom, RoutingStrategies.Tunnel);
        // Ctrl+C и Ctrl+Shift+C при наличии выделения копируем сами (с обрезкой хвостовых пробелов),
        // иначе контрол скопирует строки целиком, вместе с пустыми клетками справа
        terminal.AddHandler(InputElement.KeyDownEvent, OnCopyKey, RoutingStrategies.Tunnel);
        // Ctrl+Shift+V и Shift+Insert вставляем сами: встроенная вставка контрола шлёт текст буфера
        // как есть, а строки в буфере Windows кончаются на \r\n — сервер понимает CR и LF как два
        // Enter, и многострочная команда обрывается после первой строки
        terminal.AddHandler(InputElement.KeyDownEvent, OnPasteKey, RoutingStrategies.Tunnel);
        TrackSelection(terminal);
        terminal.AddHandler(InputElement.KeyUpEvent, OnEscapeKey, RoutingStrategies.Tunnel);
        return terminal;
    }

    private static void OnKeyScrollToBottom(object? sender, KeyEventArgs e)
    {
        if (sender is not TerminalControl terminal) return;
        if (e.Key is Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LWin or Key.RWin or Key.CapsLock or Key.NumLock or Key.Scroll or Key.PageUp or Key.PageDown) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && e.Key is Key.Home or Key.End) return; // листание истории
        try
        {
            var buffer = terminal.Terminal.Buffer;
            if (buffer.YDisp != buffer.YBase) terminal.Terminal.ScrollToBottom();
        }
        catch
        {
            // терминал ещё не готов
        }
    }

    // Выделение, попавшее в буфер обмена, снимается, когда в буфер положили что-то другое: у буфера Windows есть счётчик
    // изменений, по нему и сравниваем (событий об изменении буфера в Avalonia нет).
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    private static readonly List<(WeakReference<TerminalControl> Terminal, uint[] Sequence)> Tracked = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TerminalControl, uint[]> Sequences = new();
    private static DispatcherTimer? _clipboardTimer;

    private static void TrackSelection(TerminalControl terminal)
    {
        if (!OperatingSystem.IsWindows()) return;
        var sequence = new uint[1];
        Sequences.Add(terminal, sequence);
        Tracked.Add((new WeakReference<TerminalControl>(terminal), sequence));
        _clipboardTimer ??= StartClipboardTimer();
    }

    private static DispatcherTimer StartClipboardTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        timer.Tick += (_, _) => CheckClipboard();
        timer.Start();
        return timer;
    }

    private static void CheckClipboard()
    {
        Tracked.RemoveAll(t => !t.Terminal.TryGetTarget(out _));
        uint now = 0;
        foreach (var (reference, sequence) in Tracked)
        {
            if (sequence[0] == 0 || !reference.TryGetTarget(out var terminal)) continue;
            if (now == 0) now = GetClipboardSequenceNumber();
            if (sequence[0] == now) continue;
            sequence[0] = 0;
            try { terminal.Terminal.Selection.ClearSelection(); } catch { /* терминал закрыт */ }
            terminal.InvalidateVisual();
        }
    }

    private static async Task CopySelectionAsync(TerminalControl terminal)
    {
        try
        {
            // Контрол кладёт в буфер выделенные строки целиком, вместе с пустыми клетками-заполнителями
            // справа от текста; собираем текст сами, оставляя только существующие символы.
            var text = GetSelectionText(terminal);
            if (text is not null)
            {
                if (text.Length > 0) await SetClipboardTextAsync(terminal, text);
            }
            else
            {
                await terminal.CopyAsync(); // не удалось прочитать выделение напрямую — как раньше
            }
            if (OperatingSystem.IsWindows() && terminal.Terminal.Selection.HasSelection && Sequences.TryGetValue(terminal, out var sequence))
                sequence[0] = GetClipboardSequenceNumber();
        }
        catch
        {
            // буфер занят другой программой: выделение остаётся, копирование можно повторить
        }
    }

    private static async Task SetClipboardTextAsync(TerminalControl terminal, string text)
    {
        var clipboard = TopLevel.GetTopLevel(terminal)?.Clipboard;
        if (clipboard is null) return;
        await clipboard.SetTextAsync(text.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n"));
    }

    /// <summary>
    /// Текст выделения без хвостовых пробелов-заполнителей (как в PuTTY): строки, кончающиеся раньше края
    /// экрана, копируются до последнего символа. null — выделения нет или терминал ещё не готов.
    /// </summary>
    private static string? GetSelectionText(TerminalControl terminal)
    {
        var selection = terminal.Terminal.Selection;
        if (!selection.HasSelection || !selection.TryGetSelection(out var range)) return null;
        var buffer = terminal.Terminal.Buffer;
        var text = new System.Text.StringBuilder();
        for (var i = range.StartY; i <= range.EndY; i++)
        {
            if (i < 0 || i >= buffer.Lines.Length) continue;
            var line = buffer.Lines[i];
            if (line is null || !range.TryGetRowSpan(i, terminal.Terminal.Cols, out var startX, out var endX)) continue;
            text.Append(line.TranslateToString(trimRight: true, startX, endX + 1));
            var next = i + 1 < buffer.Lines.Length ? buffer.Lines[i + 1] : null;
            if (i < range.EndY && (next is null || !next.IsWrapped))
                text.Append('\n');
        }
        return text.ToString();
    }

    private static void OnCopyKey(object? sender, KeyEventArgs e)
    {
        if (sender is not TerminalControl terminal) return;
        if (e.Key != Key.C) return;
        if (e.KeyModifiers is not (KeyModifiers.Control or KeyModifiers.Control | KeyModifiers.Shift)) return;
        try
        {
            if (!terminal.Terminal.Selection.HasSelection) return; // без выделения контрол отправит ^C, как обычно
        }
        catch
        {
            return; // терминал ещё не готов
        }
        e.Handled = true;
        _ = CopySelectionAsync(terminal);
    }

    private static void OnEscapeKey(object? sender, KeyEventArgs e)
    {
        if (sender is not TerminalControl terminal || e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None) return;
        e.Handled = true;
        if (e.RoutedEvent == InputElement.KeyDownEvent) _ = terminal.SendInputAsync("\u001b");
    }

    private static void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not TerminalControl terminal) return;
        var point = e.GetCurrentPoint(terminal);
        if (point.Properties.IsLeftButtonPressed)
        {
            _pressAt = point.Position;
            _pressClicks = e.ClickCount;
        }
        if (!point.Properties.IsRightButtonPressed) return;
        e.Handled = true;
        // вставка работает и без фокуса, но клавиатура должна следовать за мышью: если фокус остался
        // в панели проводника, набор после правого щелчка уходил бы не в терминал
        terminal.Focus();
        _ = PasteAsync(terminal);
    }

    private static void OnPasteKey(object? sender, KeyEventArgs e)
    {
        if (sender is not TerminalControl terminal) return;
        var paste = e.Key switch
        {
            Key.V => e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift),
            Key.Insert => e.KeyModifiers == KeyModifiers.Shift,
            _ => false,
        };
        if (!paste) return;
        e.Handled = true;
        _ = PasteAsync(terminal);
    }

    /// <summary>
    /// Вставка из буфера обмена. Буфер Windows может быть на мгновение занят другой программой (или нашим же
    /// копированием выделенного), поэтому при сбое пробуем ещё раз, а в конце вставляем текст напрямую.
    /// Причина сбоя пишется в paste.log рядом с настройками.
    /// </summary>
    private static async Task PasteAsync(TerminalControl terminal)
    {
        Exception? last = null;
        string? text = null;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                var clipboard = TopLevel.GetTopLevel(terminal)?.Clipboard;
                text = clipboard is null ? null : await clipboard.TryGetTextAsync();
                last = null;
                break;
            }
            catch (Exception ex)
            {
                last = ex;
                await Task.Delay(60);
            }
        }

        if (string.IsNullOrEmpty(text))
        {
            LogPasteFailure(last); // пустой буфер — не сбой, в журнал не пишем
            return;
        }

        try
        {
            // Paste() ядра терминала готовит текст к вставке как надо: \r\n и \n из буфера Windows
            // превращает в \r (один Enter на строку — иначе после «\» в конце строки приходит второй
            // Enter и команда обрывается, а её продолжение съедает запущенная программа), выбрасывает
            // посторонние control-символы, а при включённом на сервере bracketed paste обрамляет 200~/201~
            terminal.Terminal.Paste(text);
        }
        catch
        {
            // запасной путь — ввод напрямую, тоже с переводом строк в \r
            try
            {
                await terminal.SendInputAsync(text.Replace("\r\n", "\r").Replace('\n', '\r'));
            }
            catch (Exception ex)
            {
                LogPasteFailure(ex);
            }
        }
    }

    private static void LogPasteFailure(Exception? ex)
    {
        if (ex is null) return;
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SshKa", "paste.log");
            File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {ex}{Environment.NewLine}");
        }
        catch
        {
            // журнал нужен только для разбора, его отсутствие не должно ничего ломать
        }
    }

    public const string BundledFont = "Kibernetyk Mono";
    private const string BundledFontUri = "avares://SshKa.App/Assets/Fonts#" + BundledFont;

    /// <summary>Шрифт из списка настроек; встроенный Kibernetyk Mono подключается из ресурсов программы.</summary>
    public static FontFamily ResolveFont(string families)
    {
        var parts = families.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(f => f.Equals(BundledFont, StringComparison.OrdinalIgnoreCase) ? BundledFontUri : f);
        return new FontFamily(string.Join(", ", parts));
    }

    /// <summary>Подставляет текущие настройки шрифта (вызывается и для уже открытых терминалов).</summary>
    public static void ApplySettings(TerminalControl terminal)
    {
        var settings = AppSettings.Current;
        terminal.FontFamily = ResolveFont(settings.TerminalFontFamily);
        terminal.FontSize = settings.TerminalFontSize;
        terminal.FontWeight = FontWeight.Normal;
        if (terminal.Parent is Grid { Parent: Border border }) border.Padding = EdgeOf(settings.TerminalFontSize);
    }

    /// <summary>Терминал в рамке с отступом слева примерно в полсимвола; фон рамки совпадает с фоном терминала.</summary>
    public static Border Host(TerminalControl terminal)
    {
        // пустой маркер на месте курсора, пока окно или терминал неактивны (как в MobaXterm)
        var outline = new Border
        {
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.Parse("#D8D8D8")),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            IsVisible = false,
        };
        var grid = new Grid { Children = { terminal, outline } };
        var host = new Border
        {
            Background = Back,
            Padding = EdgeOf(AppSettings.Current.TerminalFontSize),
            Child = grid,
        };

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        timer.Tick += (_, _) => UpdateCursor(terminal, outline);
        host.AttachedToVisualTree += (_, _) => timer.Start();
        host.DetachedFromVisualTree += (_, _) => timer.Stop();
        return host;
    }

    /// <summary>Для проверки внешнего вида: считать терминал неактивным.</summary>
    internal static bool ForceInactive;

    /// <summary>Активный терминал показывает залитый курсор-блок, неактивный (окно в фоне или фокус в другом месте) — пустой контур.</summary>
    internal static void UpdateCursor(TerminalControl terminal, Border outline)
    {
        var window = TopLevel.GetTopLevel(terminal) as Window;
        var active = !ForceInactive && window is { IsActive: true } && terminal.IsKeyboardFocusWithin;
        try
        {
            terminal.SuppressCursor = !active;
            if (active || terminal.CharWidth <= 0 || terminal.CharHeight <= 0)
            {
                outline.IsVisible = false;
                return;
            }

            var buffer = terminal.Terminal.Buffer;
            var row = buffer.YBase + buffer.Y - buffer.YDisp;
            outline.Width = terminal.CharWidth;
            outline.Height = terminal.CharHeight;
            outline.Margin = new Thickness(buffer.X * terminal.CharWidth + terminal.GutterWidth, row * terminal.CharHeight, 0, 0);
            outline.IsVisible = row >= 0 && row < terminal.Terminal.Rows;
        }
        catch
        {
            outline.IsVisible = false; // терминал ещё не готов
        }
    }

    private static Thickness EdgeOf(double fontSize) => new(Math.Round(fontSize * 0.28), 0, 0, 0);

    // Щелчок, которым окно выводится на передний план, часто сдвигает мышь на пару пикселей и выделяет один символ,
    // а копирование на выделение затирало буфер обмена. Одиночный щелчок почти без движения выделением не считаем.
    private static Point _pressAt;
    private static int _pressClicks;

    private static void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (sender is not TerminalControl terminal || !AppSettings.Current.CopyOnSelect) return;
        if (e.InitialPressMouseButton != MouseButton.Left) return;
        if (_pressClicks <= 1)
        {
            var moved = e.GetPosition(terminal) - _pressAt;
            var threshold = Math.Max(terminal.CharWidth, 8);
            if (Math.Abs(moved.X) < threshold && Math.Abs(moved.Y) < terminal.CharHeight / 2) return;
        }
        // CopyAsync копирует только непустое выделение; обычный щелчок буфер не трогает
        _ = CopySelectionAsync(terminal);
    }
}
