using System.Collections.ObjectModel;

namespace Jarvis.Shell;

/// <summary>
/// The message box. A command stays in the box until the shell has accepted it (Submit returns), and only then is it cleared. An
/// attachment is a file the owner chose on purpose: it is passed as an explicit reference, never read or uploaded here, and a dropped
/// program or script is only ever a reference (nothing in the shell can run it).
/// </summary>
public sealed class ComposerViewModel : Observable
{
    public const int MaxAttachments = 5;
    public const int MaxLength = 4000;

    private readonly ShellCore _core;
    private string _text = string.Empty;

    public ComposerViewModel(ShellCore core)
    {
        _core = core;
        SendCommand = new RelayCommand(_ => Send(), _ => CanSend);
        Attachments.CollectionChanged += (_, _) => SendCommand.Refresh();
    }

    public ObservableCollection<string> Attachments { get; } = [];

    public RelayCommand SendCommand { get; }

    public string Text
    {
        get => _text;
        set
        {
            if (Set(ref _text, value ?? string.Empty))
            {
                Raise(nameof(CanSend));
                Raise(nameof(Rtl));
                SendCommand.Refresh();
            }
        }
    }

    public bool Rtl => TextDirection.IsRightToLeft(_text);

    public bool CanSend => !string.IsNullOrWhiteSpace(_text) && _text.Length <= MaxLength;

    /// <summary>Adds an owner-chosen file. Only existing files are accepted; folders and missing paths are ignored.</summary>
    public bool Attach(string path)
    {
        if (Attachments.Count >= MaxAttachments || string.IsNullOrWhiteSpace(path) || !File.Exists(path)
            || Attachments.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        Attachments.Add(path);
        return true;
    }

    public void Detach(string path) => Attachments.Remove(path);

    /// <summary>Submits the command. The text is only cleared once the shell has accepted it; returns the new command or null.</summary>
    public CommandViewModel? Send()
    {
        if (!CanSend)
        {
            return null;
        }

        var command = _core.Submit(_text, [.. Attachments]);
        Text = string.Empty;
        Attachments.Clear();
        return command;
    }
}
