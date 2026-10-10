using System.Text;
using Jarvis.Core.Lifecycle;
using Jarvis.Core.Operations;

namespace Jarvis.Infrastructure.Runtime;

/// <summary>
/// A read-only diagnostic of the stored Tasks: state, attempt and executor, and how each Task's Operations ended. It marks a RUNNING Task
/// whose only Operations have already finished as "not closed", which is how Tasks from before Task closure existed look. It never
/// changes anything, and it does not guess an outcome for them: closing needs the authoritative evidence, not a migration.
/// </summary>
public static class TaskReport
{
    public static string Create(SqliteDatabase database)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT json FROM tasks ORDER BY id";
        var tasks = new List<TaskSnapshot>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                tasks.Add(SnapshotJson.TaskFromJson(reader.GetString(0)));
            }
        }

        var store = new SqliteStateStore(database);
        var text = new StringBuilder();
        text.AppendLine($"Tasks: {tasks.Count}");
        foreach (var group in tasks.GroupBy(t => t.State.Name).OrderBy(g => g.Key))
        {
            text.AppendLine($"  {group.Key}: {group.Count()}");
        }

        foreach (var task in tasks.Where(t => !t.State.IsTerminal))
        {
            var operations = store.OperationsOf(task.Id);
            text.AppendLine($"{task.Id.Value}  {task.State.Name}  attempt={(task.ActiveAttempt is null ? "none" : "active")}  executor={(task.Executor is null ? "none" : "held")}  operations={operations.Count}  {Note(task, operations)}");
        }

        return text.ToString().TrimEnd();
    }

    private static string Note(TaskSnapshot task, IReadOnlyList<Operation> operations)
    {
        if (!ReferenceEquals(task.State, TaskState.Running) || operations.Count == 0)
        {
            return string.Empty;
        }

        if (operations.Any(o => o.HasUnresolvedUnknownOutcome))
        {
            return "(unresolved unknown outcome)";
        }

        return operations.All(o => o.IsSucceeded && !o.HasActiveAttempt)
            ? "(RUNNING although its operations succeeded: not closed)"
            : operations.Any(o => o.HasActiveAttempt) ? "(operation attempt active)" : "(operation finished but retryable or failed: left open)";
    }
}
