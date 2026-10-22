using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace Omi.Shell;

/// <summary>Marshals presentation updates onto the UI thread. The WPF shell supplies a Dispatcher-backed one; tests run inline.</summary>
public interface IShellDispatcher
{
    void Post(Action action);
}

public sealed class ImmediateDispatcher : IShellDispatcher
{
    public void Post(Action action) => action();
}

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null) : ICommand
{
    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => canExecute?.Invoke(parameter) ?? true;

    public void Execute(object? parameter) => execute(parameter);

    public void Refresh() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>Which way a text runs. Arabic and Hebrew text is right-to-left; everything else, including mixed text led by Latin, is left-to-right.</summary>
public static class TextDirection
{
    public static bool IsRightToLeft(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        foreach (var ch in text)
        {
            if (IsStrongRtl(ch))
            {
                return true;
            }

            if (char.IsLetter(ch))
            {
                return false;
            }
        }

        return false;
    }

    private static bool IsStrongRtl(char ch) =>
        ch is >= '֐' and <= 'ࣿ' || ch is >= 'יִ' and <= '﷿' || ch is >= 'ﹰ' and <= '﻿';
}

public enum CommandPhase
{
    Accepted,
    Thinking,
    Executing,
    WaitingApproval,
    Completed,
    Failed,
    Cancelled,
}

/// <summary>What the central OMI visual shows. Listening, Transcribing and Speaking are reserved for the future voice system.</summary>
public enum OrbState
{
    Offline,
    Idle,
    Thinking,
    Executing,
    WaitingApproval,
    Error,
    Listening,
    Transcribing,
    Speaking,
}

public enum ApprovalCardState
{
    Pending,
    Approved,
    Denied,
    Expired,
}

public enum AiAvailability
{
    Available,
    Degraded,
    Unavailable,
}

public enum TelegramStatus
{
    NotConfigured,
    Connecting,
    Connected,
    Disconnected,
}

/// <summary>
/// An approval as the desktop shows it. Its buttons are the only way to decide it, and they call the same approval authority that
/// Telegram's buttons call: the card never decides anything itself, and once it is no longer pending it cannot be changed.
/// </summary>
public sealed class ApprovalCardViewModel : Observable
{
    private readonly Func<string, bool, bool> _decide;
    private ApprovalCardState _state = ApprovalCardState.Pending;

    public ApprovalCardViewModel(string id, string summary, string? warning, DateTimeOffset expiresAt, Func<string, bool, bool> decide, bool arabic = false)
    {
        Arabic = arabic;
        Id = id;
        Summary = summary;
        Warning = warning;
        ExpiresAt = expiresAt;
        _decide = decide;
        ApproveCommand = new RelayCommand(_ => Decide(true), _ => IsPending);
        DenyCommand = new RelayCommand(_ => Decide(false), _ => IsPending);
    }

    public string Id { get; }

    public bool Arabic { get; }

    public string Title => Arabic ? "يريد OMI أن:" : "OMI wants to:";

    public string ApproveLabel => Arabic ? "موافق" : "Approve";

    public string DenyLabel => Arabic ? "رفض" : "Deny";

    public string Summary { get; }

    public bool SummaryRtl => TextDirection.IsRightToLeft(Summary);

    public string? Warning { get; }

    public DateTimeOffset ExpiresAt { get; }

    public RelayCommand ApproveCommand { get; }

    public RelayCommand DenyCommand { get; }

    public ApprovalCardState State
    {
        get => _state;
        private set
        {
            if (Set(ref _state, value))
            {
                Raise(nameof(IsPending));
                Raise(nameof(StateText));
                ApproveCommand.Refresh();
                DenyCommand.Refresh();
            }
        }
    }

    public bool IsPending => _state == ApprovalCardState.Pending;

    public string StateText => (_state, Arabic) switch
    {
        (ApprovalCardState.Approved, true) => "تمت الموافقة",
        (ApprovalCardState.Approved, false) => "Approved",
        (ApprovalCardState.Denied, true) => "تم الرفض",
        (ApprovalCardState.Denied, false) => "Denied",
        (ApprovalCardState.Expired, true) => "انتهت المهلة",
        (ApprovalCardState.Expired, false) => "Expired",
        (_, true) => "بانتظار قرارك",
        _ => "Waiting for you",
    };

    /// <summary>Takes the final state reported by the approval authority (from any surface). Only a pending card can change.</summary>
    internal void Resolve(ApprovalCardState state)
    {
        if (_state == ApprovalCardState.Pending && state != ApprovalCardState.Pending)
        {
            State = state;
        }
    }

    private void Decide(bool approve)
    {
        if (!IsPending)
        {
            return;
        }

        if (_decide(Id, approve))
        {
            Resolve(approve ? ApprovalCardState.Approved : ApprovalCardState.Denied);
        }
    }
}

/// <summary>A file or folder shown as a result. The internal result id is never part of it.</summary>
public sealed record FileResultItem(string Name, string Location, string FullPath, string SizeText, string ModifiedText, string Kind, bool IsFolder)
{
    public string Glyph => IsFolder ? "" : Kind switch
    {
        "image" => "",
        "video" => "",
        "audio" => "",
        "archive" => "",
        "program" => "",
        _ => "",
    };
}

/// <summary>One owner request and everything that belongs to it: its lifecycle, its approvals, its results and its reply.</summary>
public sealed class CommandViewModel : Observable
{
    private CommandPhase _phase = CommandPhase.Accepted;
    private string? _activity;
    private string? _reply;
    private int? _progressPercent;
    private string? _progressText;
    private string? _screenshotPath;
    private bool _cancelRequested;

    public CommandViewModel(string ownerText, string origin, DateTimeOffset startedAt)
    {
        OwnerText = ownerText;
        Origin = origin;
        StartedAt = startedAt;
    }

    /// <summary>What the owner typed (or sent). Shown until the command is accepted and after.</summary>
    public string OwnerText { get; }

    public bool OwnerRtl => TextDirection.IsRightToLeft(OwnerText);

    public string Origin { get; }

    public bool FromTelegram => Origin == "telegram";

    public bool FromVoice => Origin == "voice";

    public DateTimeOffset StartedAt { get; }

    /// <summary>Internal Brain command id. Never displayed.</summary>
    internal string? BrainCommandId { get; set; }

    internal Action? CancelAction { get; set; }

    public CommandPhase Phase
    {
        get => _phase;
        internal set
        {
            if (Set(ref _phase, value))
            {
                Raise(nameof(IsFinished));
                Raise(nameof(IsRunning));
                Raise(nameof(PhaseText));
                Raise(nameof(StatusLine));
                Raise(nameof(ShowProgress));
            }
        }
    }

    public bool IsFinished => _phase is CommandPhase.Completed or CommandPhase.Failed or CommandPhase.Cancelled;

    /// <summary>The lifecycle state in the owner's language (Arabic for an Arabic command).</summary>
    public string PhaseText => (_phase, OwnerRtl) switch
    {
        (CommandPhase.Accepted, true) => "تم الاستلام",
        (CommandPhase.Thinking, true) => "يفكّر…",
        (CommandPhase.Executing, true) => "ينفّذ…",
        (CommandPhase.WaitingApproval, true) => "بانتظار موافقتك",
        (CommandPhase.Completed, true) => "اكتمل",
        (CommandPhase.Failed, true) => "تعذّر",
        (CommandPhase.Cancelled, true) => "أُلغي",
        (CommandPhase.Accepted, false) => "Accepted",
        (CommandPhase.Thinking, false) => "Thinking…",
        (CommandPhase.Executing, false) => "Working…",
        (CommandPhase.WaitingApproval, false) => "Waiting for your approval",
        (CommandPhase.Completed, false) => "Done",
        (CommandPhase.Failed, false) => "Failed",
        _ => "Cancelled",
    };

    /// <summary>What to show under the message while it runs: what it is doing, or its state.</summary>
    public string StatusLine => string.IsNullOrEmpty(_activity) || _phase == CommandPhase.WaitingApproval
        ? PhaseText
        : PhaseText.TrimEnd('…') + " · " + _activity;

    /// <summary>Whether the working indicator shows: a command that is waiting for the owner is not "busy".</summary>
    public bool ShowProgress => IsRunning && _phase != CommandPhase.WaitingApproval;

    /// <summary>How many real changes (not reads) this command has already carried out. Lets a late failure be reported honestly.</summary>
    internal int ChangesDone { get; set; }

    public bool IsRunning => !IsFinished;

    /// <summary>A short human description of what is happening right now, or null.</summary>
    public string? Activity
    {
        get => _activity;
        internal set
        {
            if (Set(ref _activity, value))
            {
                Raise(nameof(StatusLine));
            }
        }
    }

    public string? Reply
    {
        get => _reply;
        internal set
        {
            if (Set(ref _reply, value))
            {
                Raise(nameof(ReplyRtl));
            }
        }
    }

    public bool ReplyRtl => TextDirection.IsRightToLeft(_reply);

    /// <summary>Real progress (a file copy, an archive), or null when none is reported: the UI then shows an indeterminate state.</summary>
    public int? ProgressPercent
    {
        get => _progressPercent;
        internal set => Set(ref _progressPercent, value);
    }

    public string? ProgressText
    {
        get => _progressText;
        internal set => Set(ref _progressText, value);
    }

    public string? ScreenshotPath
    {
        get => _screenshotPath;
        internal set => Set(ref _screenshotPath, value);
    }

    public bool CancelRequested
    {
        get => _cancelRequested;
        internal set => Set(ref _cancelRequested, value);
    }

    public ObservableCollection<ApprovalCardViewModel> Approvals { get; } = [];

    public ObservableCollection<FileResultItem> Files { get; } = [];

    public void Cancel()
    {
        if (IsRunning && !CancelRequested)
        {
            CancelRequested = true;
            CancelAction?.Invoke();
        }
    }
}

public sealed record ActiveTaskItem(string Key, string Title, string Detail, int? Percent, string Elapsed, bool WaitingForApproval);

public sealed record ActivityItem(string Text, bool Success, DateTimeOffset At);

/// <summary>One line of an import preview, ready to show.</summary>
public sealed record ImportRowViewModel(string Label, string Action, string Detail);

/// <summary>What choosing a profile file produced: counts and rows to review, or a plain error. Showing it changes nothing.</summary>
public sealed class MemoryImportPreview
{
    public string FileName { get; init; } = string.Empty;

    public string? Error { get; init; }

    public string? Token { get; init; }

    public string Summary { get; init; } = string.Empty;

    public IReadOnlyList<ImportRowViewModel> Rows { get; init; } = [];

    public IReadOnlyList<string> Warnings { get; init; } = [];

    public bool CanImport => Token is not null && Error is null;

    public bool HasError => Error is not null;

    public static MemoryImportPreview Failed(string fileName, string error) => new() { FileName = fileName, Error = error };

    public static MemoryImportPreview From(string fileName, Omi.Memory.ImportPlan plan, string? token)
    {
        var rows = plan.Entries
            .OrderBy(e => e.Action)
            .ThenBy(e => e.Category)
            .ThenBy(e => e.Key, StringComparer.Ordinal)
            .Select(e => new ImportRowViewModel(
                Omi.Brain.MemoryWords.Category(e.Category, false) + " · " + Omi.Brain.MemoryWords.Label(e.Key, false),
                e.Action.ToString(),
                e.Action switch
                {
                    Omi.Memory.ImportAction.Update => $"{e.ExistingValue} → {e.Value}",
                    Omi.Memory.ImportAction.New or Omi.Memory.ImportAction.Unchanged => e.Value ?? string.Empty,
                    _ => e.Reason ?? string.Empty,
                }))
            .ToList();
        var summary = $"New: {plan.Count(Omi.Memory.ImportAction.New)} · Updates: {plan.Count(Omi.Memory.ImportAction.Update)} · " +
                      $"Unchanged: {plan.Count(Omi.Memory.ImportAction.Unchanged)} · Rejected: {plan.Count(Omi.Memory.ImportAction.Rejected)} · " +
                      $"Invalid: {plan.Count(Omi.Memory.ImportAction.Invalid)}";
        return new MemoryImportPreview { FileName = fileName, Token = token, Summary = summary, Rows = rows, Warnings = plan.Warnings };
    }
}

/// <summary>One remembered fact as the owner sees it: a friendly label and the value, with a way to forget just this one.</summary>
public sealed class MemoryItemViewModel(string label, string value, ICommand forget)
{
    public string Label { get; } = label;

    public string Value { get; } = value;

    public ICommand ForgetCommand { get; } = forget;
}

/// <summary>One item of the personal agent panel (a project, goal, follow-up or upcoming schedule).</summary>
public sealed class AgentItemViewModel(int reference, string title, string detail, ICommand? action)
{
    public int Ref { get; } = reference;

    public string Title { get; } = "#" + reference + " " + title;

    public string Detail { get; } = detail;

    public ICommand? Action { get; } = action;

    public bool HasAction => Action is not null;
}

/// <summary>The Focus panel: current project, top goals, open follow-ups, upcoming and the brief.</summary>
public sealed class AgentPanelViewModel : Observable
{
    private string _focus = "No current focus";
    private string _brief = string.Empty;

    public string Focus
    {
        get => _focus;
        set => Set(ref _focus, value);
    }

    public string Brief
    {
        get => _brief;
        set => Set(ref _brief, value);
    }

    public System.Collections.ObjectModel.ObservableCollection<AgentItemViewModel> Projects { get; } = [];

    public System.Collections.ObjectModel.ObservableCollection<AgentItemViewModel> Goals { get; } = [];

    public System.Collections.ObjectModel.ObservableCollection<AgentItemViewModel> Loops { get; } = [];

    public System.Collections.ObjectModel.ObservableCollection<AgentItemViewModel> Upcoming { get; } = [];
}

/// <summary>One reminder or scheduled command in the Tasks panel.</summary>
public sealed class ScheduleItemViewModel(ScheduleRow row, ICommand pauseResume, ICommand cancel, ICommand runNow)
{
    public int Ref { get; } = row.Ref;

    public string Title { get; } = "#" + row.Ref + " " + row.Title;

    public string Detail { get; } = row.WhenText + (row.Status is "Active" ? string.Empty : " · " + row.Status.ToLowerInvariant())
        + (row.LastStatus is { Length: > 0 } last ? " · last: " + last.ToLowerInvariant() : string.Empty);

    public string Kind { get; } = row.Action == "command" ? "COMMAND" : "REMINDER";

    public bool IsPaused { get; } = row.Status == "Paused";

    public bool IsLive { get; } = row.Status is "Active" or "Paused";

    public ICommand PauseResumeCommand { get; } = pauseResume;

    public ICommand CancelCommand { get; } = cancel;

    public ICommand RunNowCommand { get; } = runNow;
}

/// <summary>One agent task in the Agent tasks panel: its goal, where it is, and what the owner can do with it.</summary>
public sealed class RunItemViewModel(RunRow row, ICommand pauseResume, ICommand cancel)
{
    public int Ref { get; } = row.Ref;

    /// <summary>The goal the run was given, exactly as the runtime reported it.</summary>
    public string Goal { get; } = row.Goal;

    public string Title { get; } = "#" + row.Ref + " " + row.Goal;

    public string Detail { get; } = Describe(row);

    public bool IsLive { get; } = row.Status is not ("Completed" or "Failed" or "Cancelled");

    public bool IsPaused { get; } = row.Status == "Paused";

    public string Status { get; } = row.Status;

    public string Origin { get; } = row.Origin;

    public string StatusText { get; } = StatusWord(row.Status);

    public string? CurrentStep { get; } = row.CurrentStep;

    public string? LatestEvent { get; } = row.LastEvent;

    public string? Result { get; } = row.Result;

    public string? Question { get; } = row.Question;

    public bool IsWaitingInput { get; } = row.Status == "WaitingInput";

    public bool IsWaitingApproval { get; } = row.Status == "WaitingApproval";

    /// <summary>Steps done out of the steps planned so far; null while nothing is planned (the bar is then indeterminate or hidden).</summary>
    public double? ProgressPercent { get; } = row.StepsTotal > 0 ? Math.Round(100.0 * row.StepsDone / row.StepsTotal) : null;

    public string ProgressText { get; } = row.StepsTotal > 0 ? $"{row.StepsDone}/{row.StepsTotal} steps" : string.Empty;

    public ICommand PauseResumeCommand { get; } = pauseResume;

    public ICommand CancelCommand { get; } = cancel;

    private static string StatusWord(string status) => status switch
    {
        "WaitingInput" => "Needs your answer",
        "WaitingApproval" => "Waiting for approval",
        "Completed" => "Completed",
        "Failed" => "Failed",
        "Cancelled" => "Cancelled",
        "Paused" => "Paused",
        _ => "Running",
    };

    private static string Describe(RunRow row)
    {
        var progress = row.StepsTotal > 0 ? $" · {row.StepsDone}/{row.StepsTotal}" : string.Empty;
        return row.Status switch
        {
            "WaitingInput" => "waiting for you: " + row.Question,
            "WaitingApproval" => "waiting for your approval" + progress,
            "Paused" => "paused" + progress,
            "Completed" => "finished" + (row.Result is { Length: > 0 } done ? " · " + done : string.Empty),
            "Failed" => "failed" + (row.Result is { Length: > 0 } failed ? " · " + failed : string.Empty),
            "Cancelled" => "cancelled",
            _ => "running" + progress + (row.CurrentStep is { Length: > 0 } step ? " · " + step : string.Empty),
        };
    }
}

/// <summary>A category of remembered facts (Preferences, Projects, Devices, Goals ...).</summary>
public sealed class MemoryGroupViewModel(string title, IReadOnlyList<MemoryItemViewModel> items)
{
    public string Title { get; } = title;

    public IReadOnlyList<MemoryItemViewModel> Items { get; } = items;
}

public sealed record AppItem(string Application, string Title, string WindowId, bool Active, string State);

/// <summary>A compact reading of the machine. Anything not supported on this device is null and simply not shown.</summary>
public sealed record StatusSnapshot
{
    public double? CpuPercent { get; init; }

    public double? RamPercent { get; init; }

    public string? RamText { get; init; }

    public string? StorageText { get; init; }

    public double? StoragePercent { get; init; }

    public int? BatteryPercent { get; init; }

    public bool? Charging { get; init; }

    public string? WifiText { get; init; }

    public bool? BluetoothOn { get; init; }

    public int? VolumePercent { get; init; }

    public bool? Muted { get; init; }

    public int? BrightnessPercent { get; init; }

    // Ready-to-show texts. A value that is not available on this device is null, so its row is simply not shown.
    public string? CpuText => CpuPercent is { } c ? $"{c:0}%" : null;

    public string? RamLabel => RamPercent is { } r ? $"{r:0}%" + (RamText is null ? string.Empty : "  ·  " + RamText) : null;

    public string? BatteryText => BatteryPercent is { } b ? $"{b}%" + (Charging == true ? "  ⚡" : string.Empty) : null;

    public string? BluetoothText => BluetoothOn is { } on ? (on ? "On" : "Off") : null;

    public string? VolumeText => VolumePercent is { } v ? (Muted == true ? "Muted" : $"{v}%") : null;

    public string? BrightnessText => BrightnessPercent is { } l ? $"{l}%" : null;
}

public sealed class StatusViewModel : Observable
{
    private StatusSnapshot _snapshot = new();

    public StatusSnapshot Snapshot
    {
        get => _snapshot;
        private set
        {
            _snapshot = value;
            Raise(nameof(Snapshot));
        }
    }

    public void Apply(StatusSnapshot snapshot) => Snapshot = snapshot;
}
