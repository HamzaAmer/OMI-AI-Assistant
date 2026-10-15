namespace Jarvis.Infrastructure.Runtime;

/// <summary>The execution journal as the authoritative source of "did it happen?" for recovery (a Task id in, a structured fact out).</summary>
public sealed class JournalExecutionFacts(ExecutionJournal journal) : Jarvis.Brain.IExecutionFacts
{
    public Jarvis.Brain.ExecutionFact Lookup(string taskId) => journal.FactOf(taskId);
}