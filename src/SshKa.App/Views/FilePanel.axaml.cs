using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SshKa.App.Files;
using SshKa.App.Localization;
using SshKa.App.Storage;
using SshKa.App.Terminal;

namespace SshKa.App.Views;

/// <summary>Проводник одной SSH-сессии: просмотр каталогов сервера, загрузка и скачивание, права доступа.</summary>
public partial class FilePanel : UserControl
{
    private static readonly Dictionary<string, string> ColumnTitles = new()
    {
        ["name"] = "Имя", ["size"] = "Размер", ["date"] = "Изменён", ["owner"] = "Владелец", ["perm"] = "Права",
    };

    /// <summary>Ход текущей загрузки или скачивания. Показывается в нижней строке окна.</summary>
    public static event Action<(string Name, double Percent)?>? TransferChanged;

    /// <summary>Началась передача (true) или закончилась (false). Операций может идти несколько параллельно
    /// (по одной на панель), поэтому видимость индикатора считается счётчиком у окна.</summary>
    public static event Action<bool>? TransferActiveChanged;

    private static readonly HashSet<CancellationTokenSource> Running = new();

    /// <summary>Отменяет все идущие сейчас загрузки и скачивания.</summary>
    public static void CancelTransfers()
    {
        lock (Running)
            foreach (var source in Running) source.Cancel();
    }

    /// <summary>Передаёт ход работы в интерфейс; после отмены новые значения не показываются.
    /// Троттлинг обязателен: SSH.NET шлёт прогресс на каждый чанк передачи (десятки тысяч на гигабайт),
    /// и без него UI-поток захлёбывается задачами диспетчера.</summary>
    private sealed class UiProgress : IProgress<TransferProgress>
    {
        private const int MinIntervalMs = 100;

        private readonly CancellationToken _token;
        private readonly Action<TransferProgress> _report;
        private long _lastShown;

        public UiProgress(CancellationToken token, Action<TransferProgress> report)
        {
            _token = token;
            _report = report;
        }

        public void Report(TransferProgress value)
        {
            var now = Environment.TickCount64;
            // последнее значение показываем всегда, промежуточные — не чаще 10 раз в секунду
            if (value.Done < value.Total && now - Interlocked.Read(ref _lastShown) < MinIntervalMs) return;
            Interlocked.Exchange(ref _lastShown, now);
            Dispatcher.UIThread.Post(() => { if (!_token.IsCancellationRequested) _report(value); });
        }
    }

    // токен отмены текущей операции (операции выполняются по одной, см. _busy)
    private CancellationToken _token;

    // её же источник отмены: нужен Detach, чтобы обрывать передачу при закрытии вкладки
    private CancellationTokenSource? _transferCts;

    // счётчик навигаций: пока грузится одна, начавшаяся позже отбрасывает результаты более ранней
    private int _navigation;

    // Connect файловой системы долог: без ограничения два параллельных вызова создали бы два клиента
    private readonly SemaphoreSlim _fsGate = new(1, 1);

    private readonly AppSettings _settings = AppSettings.Current;
    private readonly ObservableCollection<RemoteEntry> _items = new();
    private List<RemoteEntry> _current = new();
    private Func<TransferProtocol, Task<IRemoteFileSystem>>? _fsFactory;
    private IRemoteFileSystem? _fs;
    private string _path = "/";
    private bool _busy;
    private string _sortKey = "name";
    private bool _sortAscending = true;

    // пока строится форма, SelectionChanged/IsCheckedChanged срабатывают раньше, чем создаются остальные поля
    private bool _loading = true;

    public FilePanel()
    {
        InitializeComponent();
        Loc.Apply(this);
        Grid.ItemsSource = _items;
        ModeBox.SelectedIndex = (int)_settings.Transfer;
        FollowBox.IsChecked = _settings.FollowTerminal;
        Grid.AddHandler(PointerPressedEvent, OnGridPointerPressed, RoutingStrategies.Tunnel);
        _loading = false;
        Resort(); // заголовки колонок на выбранном языке
    }

    private Window? Owner => TopLevel.GetTopLevel(this) as Window;

    /// <summary>Появилась передача (true) или закончилась (false): на это время опрос сервера ставится на паузу.</summary>
    public event Action<bool>? BusyChanged;

    /// <summary>Подключает панель к открытому SSH-соединению. poller равен null у сетевых устройств:
    /// каталог шелла у них не отслеживается (exec-команды им не шлём).</summary>
    public async void Attach(SshShellConnection conn, SessionPoller? poller)
    {
        // сеанс перезапущен: клиент прошлого сеанса, если уцелел, больше не годится
        await ForgetFsAsync();
        _fsFactory = async protocol =>
        {
            IRemoteFileSystem fs = protocol == TransferProtocol.Sftp
                ? new SftpFileSystem(conn.Client.ConnectionInfo, conn.Client)
                : new ScpFileSystem(conn.Client);
            try
            {
                await fs.ConnectAsync();
            }
            catch
            {
                fs.Dispose();
                throw;
            }
            return fs;
        };
        if (poller is not null) poller.CwdChanged += cwd => Dispatcher.UIThread.Post(() => OnShellCwd(cwd));
        await NavigateAsync(null);
    }

    /// <summary>Подключает панель к произвольной файловой системе (для проверки внешнего вида без сервера).</summary>
    internal async Task AttachCustomAsync(Func<TransferProtocol, Task<IRemoteFileSystem>> factory, string? startPath = null)
    {
        _fsFactory = factory;
        await NavigateAsync(startPath);
    }

    public void Detach()
    {
        // вкладка закрывается: обрываем свою передачу, иначе на освобождённом клиенте она может
        // зависнуть навсегда — счётчик передач у окна не уменьшится, индикатор останется висеть
        try { _transferCts?.Cancel(); } catch { /* токен уже восстановлен */ }
        _fs?.Dispose();
        _fs = null;
    }

    private void OnShellCwd(string cwd)
    {
        if (FollowBox.IsChecked == true && cwd != _path && !_busy)
            _ = NavigateAsync(cwd);
    }

    // ---------- навигация ----------

    private async Task<IRemoteFileSystem> GetFsAsync()
    {
        if (_fs is not null) return _fs;
        await _fsGate.WaitAsync();
        try
        {
            if (_fs is not null) return _fs; // второй вызов дождался, пока первый создаст клиента
            _fs = await _fsFactory!(_settings.Transfer);
            return _fs;
        }
        finally
        {
            _fsGate.Release();
        }
    }

    /// <summary>Убирает файловую систему с мёртвым транспортным уровнем: следующий заход создаст свежего клиента.</summary>
    private async Task ForgetFsAsync()
    {
        await _fsGate.WaitAsync();
        try { _fs?.Dispose(); _fs = null; }
        finally { _fsGate.Release(); }
    }

    /// <summary>
    /// Обрыв транспортного уровня: клиент не подключён («Client not connected»), сокет закрыт или сервер молчит.
    /// Клиент панели — отдельное соединение, которое могло умереть, пока сеанс в консоли продолжал работать.
    /// </summary>
    private static bool IsConnectionError(Exception ex) => ex is
        Renci.SshNet.Common.SshConnectionException
        or Renci.SshNet.Common.SshOperationTimeoutException
        or System.Net.Sockets.SocketException
        or ObjectDisposedException
        or IOException;

    /// <summary>Открывает каталог; null — домашний каталог.</summary>
    private async Task NavigateAsync(string? path)
    {
        if (_fsFactory is null) return;
        var navigation = ++_navigation;
        try
        {
            Status.Text = Loc.T("Загрузка…");
            var (target, entries) = await ListAsyncWithReconnect(path);
            if (navigation != _navigation) return; // пока листался каталог, начали другую навигацию

            _current = entries.ToList();
            _path = target;
            PathBox.Text = target;
            Resort();
            Status.Text = Loc.F("{0} элементов", entries.Count);
        }
        catch (Exception ex)
        {
            if (navigation != _navigation) return; // ошибки устаревшей навигации не показываем
            Status.Text = Loc.F("Ошибка: {0}", ex.Message);
            PathBox.Text = _path;
        }
    }

    /// <summary>Список каталога; при обрыве транспорта один раз переподключается и пробует снова.</summary>
    private async Task<(string Target, IReadOnlyList<RemoteEntry> Entries)> ListAsyncWithReconnect(string? path)
    {
        var fs = await GetFsAsync();
        try
        {
            var target = path ?? await fs.HomeAsync();
            return (target, await fs.ListAsync(target));
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            await ForgetFsAsync();
            fs = await GetFsAsync(); // новый клиент — панель переподключилась сама
            var target = path ?? await fs.HomeAsync();
            return (target, await fs.ListAsync(target));
        }
    }

    private async Task<string> HomeOrRootAsync()
    {
        try { return await (await GetFsAsync()).HomeAsync(); }
        catch { return "/"; }
    }

    private async void OnPathKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        var text = (PathBox.Text ?? "").Trim();
        if (text.Length == 0) return;

        string path;
        if (text == "~" || text.StartsWith("~/"))
            path = PosixPath.Normalize(PosixPath.Combine(await HomeOrRootAsync(), text.TrimStart('~')));
        else if (text.StartsWith('/'))
            path = PosixPath.Normalize(text);
        else
            path = PosixPath.Normalize(PosixPath.Combine(_path, text));
        await NavigateAsync(path);
    }

    private async void OnUp(object? sender, RoutedEventArgs e) => await NavigateAsync(PosixPath.Parent(_path));

    private async void OnUpRowDoubleTapped(object? sender, TappedEventArgs e) => await NavigateAsync(PosixPath.Parent(_path));

    private async void OnRefresh(object? sender, RoutedEventArgs e) => await NavigateAsync(_path);

    private async void OnGridDoubleTapped(object? sender, TappedEventArgs e)
    {
        // двойной щелчок по заголовку или пустому месту не должен открывать выбранный каталог
        if (e.Source is not Visual v || !v.GetSelfAndVisualAncestors().OfType<DataGridRow>().Any()) return;
        if (Grid.SelectedItem is RemoteEntry { IsDirectory: true } or RemoteEntry { IsSymlink: true })
            await NavigateAsync(((RemoteEntry)Grid.SelectedItem).FullPath);
    }

    private async void OnModeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || ModeBox.SelectedIndex < 0) return;
        _settings.Transfer = (TransferProtocol)ModeBox.SelectedIndex;
        _settings.Save();

        // следующее обращение создаст файловую систему нужного протокола; блокируем, чтобы параллельная
        // навигация не вернула уже созданного клиента старого протокола
        await ForgetFsAsync();
        await NavigateAsync(_path);
    }

    private void OnFollowChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _settings.FollowTerminal = FollowBox.IsChecked == true;
        _settings.Save();
    }

    // ---------- сортировка ----------

    private void OnGridSorting(object? sender, DataGridColumnEventArgs e)
    {
        e.Handled = true; // сортируем сами: каталоги всегда сверху, строки меняются целиком
        if (e.Column.Tag is not string key) return;

        if (_sortKey == key) _sortAscending = !_sortAscending;
        else { _sortKey = key; _sortAscending = true; }
        Resort();
    }

    /// <summary>Каталоги всегда выше файлов; внутри групп порядок по выбранному столбцу.</summary>
    private void Resort()
    {
        var dirsFirst = _current.OrderByDescending(e => e.IsDirectory);
        IOrderedEnumerable<RemoteEntry> ordered = _sortKey switch
        {
            "size" => _sortAscending ? dirsFirst.ThenBy(e => e.Size) : dirsFirst.ThenByDescending(e => e.Size),
            "date" => _sortAscending ? dirsFirst.ThenBy(e => e.Modified) : dirsFirst.ThenByDescending(e => e.Modified),
            "owner" => _sortAscending
                ? dirsFirst.ThenBy(e => e.Owner, StringComparer.OrdinalIgnoreCase)
                : dirsFirst.ThenByDescending(e => e.Owner, StringComparer.OrdinalIgnoreCase),
            "perm" => _sortAscending ? dirsFirst.ThenBy(e => e.Mode) : dirsFirst.ThenByDescending(e => e.Mode),
            _ => _sortAscending
                ? dirsFirst.ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                : dirsFirst.ThenByDescending(e => e.Name, StringComparer.OrdinalIgnoreCase),
        };

        _items.Clear();
        foreach (var e in ordered) _items.Add(e);

        foreach (var column in Grid.Columns)
        {
            if (column.Tag is not string key) continue;
            var arrow = key != _sortKey ? "" : _sortAscending ? " ▲" : " ▼";
            column.Header = Loc.T(ColumnTitles[key]) + arrow;
        }
    }

    // ---------- контекстное меню ----------

    /// <summary>Правая кнопка выбирает строку под курсором, чтобы меню относилось именно к ней.</summary>
    private void OnGridPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(Grid).Properties.IsRightButtonPressed) return;

        var row = (e.Source as Visual)?.GetSelfAndVisualAncestors().OfType<DataGridRow>().FirstOrDefault();
        if (row?.DataContext is RemoteEntry entry)
        {
            if (Grid.SelectedItems is null || !Grid.SelectedItems.Contains(entry))
                Grid.SelectedItem = entry;
        }
        else
        {
            Grid.SelectedItems?.Clear(); // щелчок по пустому месту — меню без пунктов для файла
        }
    }

    private void OnMenuOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        var count = SelectedEntries.Count;
        MenuDownload.IsEnabled = MenuDelete.IsEnabled = MenuPermissions.IsEnabled = count > 0;
        MenuRename.IsEnabled = count == 1;
    }

    // ---------- операции ----------

    private IReadOnlyList<RemoteEntry> SelectedEntries =>
        Grid.SelectedItems?.OfType<RemoteEntry>().ToList() ?? new List<RemoteEntry>();

    /// <summary>Выполняет операцию с индикацией хода; ошибки показывает в строке состояния.</summary>
    private async Task RunAsync(string title, Func<IRemoteFileSystem, IProgress<TransferProgress>, Task> action, bool refresh)
    {
        if (_fsFactory is null || _busy) return;
        _busy = true;
        Status.Text = Loc.T(title) + "…";

        using var cts = new CancellationTokenSource();
        lock (Running) Running.Add(cts);
        _transferCts = cts;
        _token = cts.Token;
        TransferActiveChanged?.Invoke(true);
        BusyChanged?.Invoke(true); // опрос сервера ставится на паузу, пока идёт передача
        var progress = new UiProgress(cts.Token, p =>
        {
            TransferChanged?.Invoke((p.Name, p.Total > 0 ? p.Done * 100.0 / p.Total : 0));
            Status.Text = $"{Loc.T(title)}: {p.Name}";
        });

        try
        {
            await action(await GetFsAsync(), progress);
            Status.Text = $"{Loc.T(title)}: {Loc.T("готово")}";
        }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested)
            {
                Status.Text = $"{Loc.T(title)}: {Loc.T("отменено")}";
                // канал, из которого оборвали передачу, начинаем заново
                await ForgetFsAsync();
            }
            else
            {
                // передача умерла вместе с соединением: клиент больше ни на что не годится,
                // следующая навигация или передача переподключится сама
                if (IsConnectionError(ex)) await ForgetFsAsync();
                Status.Text = Loc.F("Ошибка: {0}", ex.Message);
            }
        }
        finally
        {
            lock (Running) Running.Remove(cts);
            if (_transferCts == cts) _transferCts = null;
            TransferActiveChanged?.Invoke(false);
            BusyChanged?.Invoke(false);
            _busy = false;
        }

        if (refresh) await NavigateAsync(_path);
    }

    /// <summary>
    /// Спрашивает, что делать с элементами, чьи имена уже заняты. Возвращает то, что нужно передавать,
    /// или null, если пользователь отменил операцию.
    /// </summary>
    private async Task<List<T>?> ResolveConflictsAsync<T>(
        IReadOnlyList<T> items, Func<T, string> nameOf, Func<T, bool> isFolder, Func<string, bool> exists)
    {
        var result = new List<T>();
        bool? forAll = null; // true — заменять всё, false — пропускать всё
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (!exists(nameOf(item))) { result.Add(item); continue; }

            if (forAll is null)
            {
                if (Owner is not { } owner) return null;
                switch (await Dialogs.Conflict(owner, nameOf(item), isFolder(item), more: i < items.Count - 1))
                {
                    case Dialogs.ConflictChoice.Cancel: return null;
                    case Dialogs.ConflictChoice.ReplaceAll: forAll = true; break;
                    case Dialogs.ConflictChoice.SkipAll: forAll = false; break;
                    case Dialogs.ConflictChoice.Replace: result.Add(item); continue;
                    case Dialogs.ConflictChoice.Skip: continue;
                }
            }
            if (forAll == true) result.Add(item);
        }
        return result;
    }

    private bool NameTaken(string name) => _current.Any(e => e.Name == name);

    private async void OnDownload(object? sender, RoutedEventArgs e)
    {
        var selected = SelectedEntries;
        if (selected.Count == 0) { Status.Text = Loc.T("Выберите файлы или папки"); return; }

        var storage = TopLevel.GetTopLevel(this)!.StorageProvider;
        var dialog = new FolderPickerOpenOptions
        {
            Title = Loc.T("Куда сохранить"),
            AllowMultiple = false,
        };
        // начинаем с папки прошлого скачивания, если она ещё на месте
        if (_settings.LastDownloadDir is { } last && Directory.Exists(last))
        {
            try { dialog.SuggestedStartLocation = await storage.TryGetFolderFromPathAsync(last); }
            catch { /* недоступная папка не должна мешать выбору другой */ }
        }
        var folders = await storage.OpenFolderPickerAsync(dialog);
        if (folders.Count == 0 || folders[0].TryGetLocalPath() is not { } dir) return;

        _settings.LastDownloadDir = dir;
        _settings.Save();

        var toDownload = await ResolveConflictsAsync(selected, x => x.Name, x => x.IsDirectory,
            name => File.Exists(Path.Combine(dir, name)) || Directory.Exists(Path.Combine(dir, name)));
        if (toDownload is null || toDownload.Count == 0) { Status.Text = Loc.T("Скачивание отменено"); return; }

        await RunAsync("Скачивание", async (fs, progress) =>
        {
            foreach (var entry in toDownload) await fs.DownloadAsync(entry, dir, progress, _token);
        }, refresh: false);
    }

    private async void OnUploadFiles(object? sender, RoutedEventArgs e)
    {
        var files = await TopLevel.GetTopLevel(this)!.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.T("Файлы для загрузки"),
            AllowMultiple = true,
        });
        var paths = files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        await UploadAsync(paths);
    }

    private async void OnUploadFolder(object? sender, RoutedEventArgs e)
    {
        var folders = await TopLevel.GetTopLevel(this)!.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = Loc.T("Папка для загрузки"),
            AllowMultiple = true,
        });
        var paths = folders.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        await UploadAsync(paths);
    }

    private async Task UploadAsync(IReadOnlyList<string> localPaths)
    {
        if (localPaths.Count == 0 || _fsFactory is null) return;
        var target = _path;

        // актуальный список каталога, а не показанный на экране: он мог устареть
        HashSet<string> existing;
        try
        {
            existing = (await (await GetFsAsync()).ListAsync(target)).Select(x => x.Name).ToHashSet();
        }
        catch (Exception ex)
        {
            Status.Text = Loc.F("Ошибка: {0}", ex.Message);
            return;
        }

        string NameOf(string p) => Path.GetFileName(p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var toUpload = await ResolveConflictsAsync(localPaths, NameOf, Directory.Exists, existing.Contains);
        if (toUpload is null || toUpload.Count == 0) { Status.Text = Loc.T("Загрузка отменена"); return; }

        await RunAsync("Загрузка", async (fs, progress) =>
        {
            foreach (var p in toUpload) await fs.UploadAsync(p, target, progress, _token);
        }, refresh: true);
    }

    private async void OnNewFolder(object? sender, RoutedEventArgs e)
    {
        if (Owner is not { } owner) return;
        var name = await Dialogs.AskText(owner, "Новая папка", "Название папки");
        if (string.IsNullOrWhiteSpace(name)) return;
        if (NameTaken(name.Trim())) { Status.Text = Loc.F("«{0}» уже существует", name.Trim()); return; }
        var path = PosixPath.Combine(_path, name.Trim());
        await RunAsync("Создание папки", (fs, _) => fs.CreateDirectoryAsync(path), refresh: true);
    }

    private async void OnRename(object? sender, RoutedEventArgs e)
    {
        if (Owner is not { } owner || SelectedEntries.Count != 1) { Status.Text = Loc.T("Выберите один элемент"); return; }
        var entry = SelectedEntries[0];
        var name = await Dialogs.AskText(owner, "Переименовать", "Новое имя", entry.Name);
        if (string.IsNullOrWhiteSpace(name) || name == entry.Name) return;
        if (NameTaken(name.Trim())) { Status.Text = Loc.F("«{0}» уже существует", name.Trim()); return; }
        var target = PosixPath.Combine(_path, name.Trim());
        await RunAsync("Переименование", (fs, _) => fs.RenameAsync(entry.FullPath, target), refresh: true);
    }

    private async void OnPermissions(object? sender, RoutedEventArgs e)
    {
        var selected = SelectedEntries;
        if (Owner is not { } owner || selected.Count == 0) { Status.Text = Loc.T("Выберите файлы или папки"); return; }

        var first = selected[0];
        var heading = selected.Count == 1 ? Loc.F("Права для «{0}»", first.Name) : Loc.F("Права для выбранных элементов ({0})", selected.Count);
        var initial = first.Mode >= 0 ? first.Mode : 0x1A4; // 0644, если сервер права не сообщил
        var mode = await new PermissionsDialog(heading, initial, first.IsDirectory).ShowDialog<int?>(owner);
        if (mode is not { } newMode) return;

        await RunAsync("Изменение прав", async (fs, _) =>
        {
            foreach (var entry in selected) await fs.ChangePermissionsAsync(entry.FullPath, newMode);
        }, refresh: true);
    }

    private async void OnDelete(object? sender, RoutedEventArgs e)
    {
        var selected = SelectedEntries;
        if (Owner is not { } owner || selected.Count == 0) { Status.Text = Loc.T("Выберите файлы или папки"); return; }

        var what = selected.Count == 1 ? $"«{selected[0].Name}»" : Loc.F("выбранные элементы ({0})", selected.Count);
        if (!await Dialogs.Confirm(owner, "Удаление на сервере", Loc.F("Удалить {0}? Это действие нельзя отменить.", what), "Удалить")) return;

        await RunAsync("Удаление", async (fs, _) =>
        {
            foreach (var entry in selected) await fs.DeleteAsync(entry);
        }, refresh: true);
    }
}
