using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerDesk.App.Presentation;
using ServerDesk.Core.Commands;
using ServerDesk.Core.Inventory;
using ServerDesk.Infrastructure.Ssh;

namespace ServerDesk.App.ViewModels;

/// <summary>A server the Command Center can run on (one with an SSH endpoint).</summary>
public sealed record CommandTarget(Server Server, ServerEndpoint Endpoint, EnvironmentStyle Environment)
{
    public string Label => $"{Server.Name} · {Environment.Label}";

    public bool IsProduction => Server.Environment == ServerEnvironment.Production;
}

public sealed partial class VariableInput : ObservableObject
{
    public VariableInput(string name) => Name = name;

    public string Name { get; }

    [ObservableProperty]
    public partial string Value { get; set; } = "";
}

public enum RunState
{
    Idle,
    Running,
    Done,
}

/// <summary>
/// "Komut çalıştır" sheet (design: run / rs*): one target server, template variables, a preview of
/// the exact command and its live output. Running and recording history is done by the owner.
/// </summary>
public sealed partial class CommandRunViewModel : ObservableObject, IDisposable
{
    private const int MaxOutputChars = 1024 * 1024;

    private readonly Func<CommandRunViewModel, Task> _run;
    private readonly Func<string, Task> _addFavorite;
    private readonly Action _close;
    private readonly StringBuilder _output = new();
    private readonly object _outputGate = new();
    private readonly DispatcherTimer _flushTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private bool _outputTruncated;
    private CancellationTokenSource? _cancel;

    public CommandRunViewModel(string name, string command, IReadOnlyList<CommandTarget> targets, CommandTarget? target,
        Func<CommandRunViewModel, Task> run, Func<string, Task> addFavorite, Action close)
    {
        Name = name;
        Targets = targets;
        _run = run;
        _addFavorite = addFavorite;
        _close = close;
        _flushTimer.Tick += (_, _) => FlushOutput();
        Command = command;
        Target = target;
    }

    public string Name { get; }

    public IReadOnlyList<CommandTarget> Targets { get; }

    public bool HasTargets => Targets.Count > 0;

    public ObservableCollection<VariableInput> Variables { get; } = [];

    public bool HasVariables => Variables.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Preview), nameof(IsCritical), nameof(CanEdit))]
    public partial string Command { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProductionTarget), nameof(IsCritical))]
    public partial CommandTarget? Target { get; set; }

    public bool IsProductionTarget => Target?.IsProduction == true;

    /// <summary>Set by the owner: whether the rendered command matches a critical rule.</summary>
    public Func<string, CriticalMatch?> CheckCritical { get; init; } = _ => null;

    public bool IsCritical => IsProductionTarget && TryRender(out var command) && CheckCritical(command) is not null;

    /// <summary>The command exactly as it will be sent, or why it cannot be built yet.</summary>
    public string Preview => TryRender(out var command) ? command : "Değişkenleri doldurun";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunning), nameof(IsDone), nameof(CanEdit), nameof(HasOutput))]
    public partial RunState State { get; private set; }

    public bool IsRunning => State == RunState.Running;

    public bool IsDone => State == RunState.Done;

    public bool CanEdit => State != RunState.Running;

    [ObservableProperty]
    public partial string Output { get; private set; } = "";

    public bool HasOutput => State != RunState.Idle;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResult))]
    public partial string ResultText { get; private set; } = "";

    public bool HasResult => ResultText.Length > 0;

    [ObservableProperty]
    public partial IBrush ResultColor { get; private set; } = Brushes.Gray;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string Error { get; set; } = "";

    public bool HasError => Error.Length > 0;

    partial void OnCommandChanged(string value)
    {
        var names = CommandTemplate.Variables(value);
        if (names.SequenceEqual(Variables.Select(v => v.Name))) return;
        var previous = Variables.ToDictionary(v => v.Name, v => v.Value, StringComparer.Ordinal);
        foreach (var variable in Variables) variable.PropertyChanged -= OnVariableChanged;
        Variables.Clear();
        foreach (var name in names)
        {
            var input = new VariableInput(name) { Value = previous.GetValueOrDefault(name, "") };
            input.PropertyChanged += OnVariableChanged;
            Variables.Add(input);
        }
        OnPropertyChanged(nameof(HasVariables));
    }

    private void OnVariableChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(Preview));
        OnPropertyChanged(nameof(IsCritical));
    }

    public bool TryRender(out string command)
    {
        try
        {
            command = Variables.Count == 0
                ? Command.Trim()
                : CommandTemplate.Render(Command.Trim(), Variables.ToDictionary(v => v.Name, v => v.Value, StringComparer.Ordinal));
            return command.Length > 0;
        }
        catch (ArgumentException)
        {
            command = "";
            return false;
        }
    }

    [RelayCommand]
    private async Task RunAsync()
    {
        if (IsRunning) return;
        Error = "";
        if (Target is null)
        {
            Error = "Hedef sunucu seçin.";
            return;
        }
        if (!TryRender(out _))
        {
            Error = Command.Trim().Length == 0 ? "Komut boş." : "Tüm değişkenleri doldurun.";
            return;
        }
        await _run(this);
    }

    /// <summary>Called by the owner once the command really starts; returns the token that stops it.</summary>
    internal CancellationToken Begin(string command)
    {
        _cancel = new CancellationTokenSource();
        lock (_outputGate)
        {
            _output.Clear();
            _outputTruncated = false;
        }
        Output = "";
        ResultText = "";
        State = RunState.Running;
        AppendOutput($"$ {command}\n", false);
        _flushTimer.Start();
        return _cancel.Token;
    }

    /// <summary>Thread-safe; text is shown on the next UI flush.</summary>
    internal void AppendOutput(string text, bool isError)
    {
        lock (_outputGate)
        {
            if (_output.Length >= MaxOutputChars)
            {
                _outputTruncated = true;
                return;
            }
            _output.Append(text);
        }
    }

    internal void Finish(SshCommandResult result)
    {
        Stop();
        (string Text, IBrush Color) outcome = result switch
        {
            { Cancelled: true } => ("Durduruldu", Brushes.Gray),
            { ExitCode: 0 } => ("Çıkış 0 · başarılı", new SolidColorBrush(Color.Parse("#34C759"))),
            { ExitCode: { } code } => ($"Çıkış {code}", new SolidColorBrush(Color.Parse("#FF3B30"))),
            { ExitSignal: { } signal } => ($"Sinyal ile sonlandı: {signal}", new SolidColorBrush(Color.Parse("#FF3B30"))),
            _ => ("Çıkış kodu alınamadı", Brushes.Gray),
        };
        (ResultText, ResultColor) = outcome;
    }

    internal void Fail(string message)
    {
        Stop();
        ResultText = message;
        ResultColor = new SolidColorBrush(Color.Parse("#FF3B30"));
    }

    private void Stop()
    {
        _flushTimer.Stop();
        FlushOutput();
        _cancel?.Dispose();
        _cancel = null;
        State = RunState.Done;
    }

    private void FlushOutput()
    {
        lock (_outputGate)
        {
            Output = _outputTruncated ? _output + "\n… (çıktı 1 MB’ta kesildi)" : _output.ToString();
        }
    }

    [RelayCommand]
    private void Abort() => _cancel?.Cancel();

    [RelayCommand]
    private async Task AddFavoriteAsync()
    {
        if (Command.Trim().Length > 0) await _addFavorite(Command.Trim());
    }

    /// <summary>Closing while running stops the command.</summary>
    [RelayCommand]
    public void Close()
    {
        Dispose();
        _close();
    }

    /// <summary>Stops a running command; the token source is released when the run finishes.</summary>
    public void Dispose()
    {
        _cancel?.Cancel();
        if (!IsRunning)
        {
            _flushTimer.Stop();
            _cancel?.Dispose();
            _cancel = null;
        }
    }
}

/// <summary>Adds or edits a favorite or a template.</summary>
public sealed partial class SavedCommandEditorViewModel : ObservableObject
{
    private readonly SavedCommand? _existing;
    private readonly Func<SavedCommand, Task> _save;
    private readonly Action _close;

    public SavedCommandEditorViewModel(SavedCommandKind kind, SavedCommand? existing, Func<SavedCommand, Task> save, Action close)
    {
        Kind = kind;
        _existing = existing;
        _save = save;
        _close = close;
        Name = existing?.Name ?? "";
        Command = existing?.Command ?? "";
    }

    public SavedCommandKind Kind { get; }

    public bool IsTemplate => Kind == SavedCommandKind.Template;

    public string Title => _existing is null
        ? IsTemplate ? "Yeni şablon" : "Yeni favori komut"
        : IsTemplate ? "Şablonu düzenle" : "Favoriyi düzenle";

    public string Hint => IsTemplate
        ? "Değişkenleri ${ad} biçiminde yazın; çalıştırırken sorulur ve değerler kabuk için tırnaklanır."
        : "Favoriler tek tıkla tekrar çalıştırılır.";

    [ObservableProperty]
    public partial string Name { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VariableText))]
    public partial string Command { get; set; }

    public string VariableText => CommandTemplate.Variables(Command) is { Count: > 0 } names
        ? "Değişkenler: " + string.Join(", ", names)
        : IsTemplate ? "Henüz değişken yok" : "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string Error { get; set; } = "";

    public bool HasError => Error.Length > 0;

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (Name.Trim().Length == 0 || Command.Trim().Length == 0)
        {
            Error = "Ad ve komut gerekli.";
            return;
        }
        var command = _existing is null
            ? new SavedCommand(Guid.NewGuid(), Kind, Name.Trim(), Command.Trim(), DateTimeOffset.Now)
            : _existing with { Name = Name.Trim(), Command = Command.Trim() };
        try
        {
            await _save(command);
            _close();
        }
        catch (InventoryConflictException ex)
        {
            Error = ex.Message;
        }
    }

    [RelayCommand]
    private void Cancel() => _close();
}

/// <summary>A sheet shown over everything that ends with an answer; Esc cancels it.</summary>
public interface IPrompt
{
    void Cancel();
}

public interface IPrompt<T> : IPrompt
{
    Task<T> Result { get; }
}

/// <summary>
/// Confirmation for a risky action (design: cf*). On Production the server name must be typed.
/// A warning and error-reduction layer, not a security boundary.
/// </summary>
public sealed partial class CriticalConfirmViewModel : ObservableObject, IPrompt<bool>
{
    private readonly TaskCompletionSource<bool> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A critical command on a Production server.</summary>
    public CriticalConfirmViewModel(string serverName, string command, CriticalMatch match, bool isInteractive)
        : this(serverName, $"Production’da kritik komut: {match?.Rule}", command, "Onayla ve çalıştır", requireTyping: true)
    {
        ArgumentNullException.ThrowIfNull(match);
        Rule = match.Rule;
        IsInteractive = isInteractive;
        Note += " Onay, Komut Merkezi geçmişine kaydedilir.";
    }

    public CriticalConfirmViewModel(string serverName, string title, string detail, string confirmText, bool requireTyping, string? lead = null)
    {
        ServerName = serverName;
        Lead = lead ?? (requireTyping
            ? $"{serverName} bir Production sunucusu. Devam etmeden önce onayınız gerekiyor."
            : $"Sunucu: {serverName}. Bu işlem geri alınamaz.");
        Title = title;
        Command = detail;
        ConfirmText = confirmText;
        RequireTyping = requireTyping;
    }

    public string ServerName { get; }

    public string Title { get; }

    /// <summary>The command or the list of affected items.</summary>
    public string Command { get; }

    public string ConfirmText { get; }

    /// <summary>The line under the title.</summary>
    public string Lead { get; }

    public string Note { get; } = "Bu bir uyarı ve hata azaltma katmanıdır; yetki sınırı yerine geçmez.";

    public bool RequireTyping { get; }

    public string Rule { get; } = "";

    public bool IsInteractive { get; }

    public Task<bool> Result => _result.Task;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConfirm))]
    public partial string Typed { get; set; } = "";

    public bool CanConfirm => !RequireTyping || string.Equals(Typed.Trim(), ServerName, StringComparison.Ordinal);

    [RelayCommand]
    private void Confirm()
    {
        if (CanConfirm) _result.TrySetResult(true);
    }

    [RelayCommand]
    public void Cancel() => _result.TrySetResult(false);
}
