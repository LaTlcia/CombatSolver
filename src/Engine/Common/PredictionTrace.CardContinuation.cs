namespace CombatSolver.Engine.Common;

internal sealed partial class PredictionTrace
{
    internal TraceScope ResumeManualCardChoice(PredictionTraceFrame frame)
    {
        if (_depth != 0 || frame.Parent != null || frame.Invocation.Action != PredictionActionKind.CardPlay)
            throw new InvalidOperationException("Manual card continuation requires an inactive trace and one root CardPlay frame.");
        if (_slots.Length == 0) _slots = new Slot[4];
        _slots[0] = new Slot { Source = frame.Source, Invocation = frame.Invocation, Materialized = frame };
        _depth = 1;
        return new TraceScope(this, 1);
    }
}
