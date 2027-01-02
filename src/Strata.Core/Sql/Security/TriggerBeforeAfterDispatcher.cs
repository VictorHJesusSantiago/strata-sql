using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Strata.Core.Sql.Security
{
    public sealed class TriggerRowContext
    {
        public TriggerRowContext(
            string tableName,
            TriggerEvent triggerEvent,
            IReadOnlyDictionary<string, object?>? oldRow,
            IDictionary<string, object?>? newRow,
            IReadOnlyCollection<string>? changedColumns,
            string? actor,
            int depth)
        {
            TableName = tableName;
            Event = triggerEvent;
            OldRow = oldRow;
            NewRow = newRow;
            ChangedColumns = changedColumns ?? Array.Empty<string>();
            Actor = actor;
            Depth = depth;
        }

        public string TableName { get; }
        public TriggerEvent Event { get; }
        public IReadOnlyDictionary<string, object?>? OldRow { get; }
        public IDictionary<string, object?>? NewRow { get; }
        public IReadOnlyCollection<string> ChangedColumns { get; }
        public string? Actor { get; }
        public int Depth { get; }
    }

    public sealed record TriggerHandlerResult(bool Cancel = false, string? CancelReason = null)
    {
        public static TriggerHandlerResult Continue { get; } = new TriggerHandlerResult(false, null);

        public static TriggerHandlerResult Abort(string reason)
        {
            if (string.IsNullOrWhiteSpace(reason))
            {
                throw new ArgumentException("Cancel reason cannot be empty.", nameof(reason));
            }

            return new TriggerHandlerResult(true, reason);
        }
    }

    public sealed record TriggerExecutionRecord(
        string TriggerName,
        TriggerTiming Timing,
        TriggerEvent Event,
        string TableName,
        bool Succeeded,
        bool Cancelled,
        string? CancelReason,
        string? ErrorMessage,
        TimeSpan Elapsed,
        int Depth);

    public sealed record TriggerDispatchResult(
        bool Cancelled,
        string? CancelReason,
        IReadOnlyList<TriggerExecutionRecord> Executed,
        IReadOnlyDictionary<string, object?>? FinalNewRow);

    public sealed class TriggerBeforeAfterDispatcher
    {
        private readonly TriggerDefinitionStore _store;
        private readonly int _maxRecursionDepth;
        private readonly Dictionary<string, Func<TriggerDefinition, TriggerRowContext, TriggerHandlerResult>> _handlers =
            new Dictionary<string, Func<TriggerDefinition, TriggerRowContext, TriggerHandlerResult>>(StringComparer.OrdinalIgnoreCase);
        private Func<TriggerDefinition, TriggerRowContext, TriggerHandlerResult>? _fallbackHandler;
        private Func<string, TriggerRowContext, bool>? _whenEvaluator;

        public TriggerBeforeAfterDispatcher(TriggerDefinitionStore store, int maxRecursionDepth = 16)
        {
            ArgumentNullException.ThrowIfNull(store);
            if (maxRecursionDepth < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxRecursionDepth), "Max recursion depth must be at least 1.");
            }

            _store = store;
            _maxRecursionDepth = maxRecursionDepth;
        }

        public int MaxRecursionDepth => _maxRecursionDepth;

        public void RegisterHandler(
            string triggerName,
            Func<TriggerDefinition, TriggerRowContext, TriggerHandlerResult> handler)
        {
            if (string.IsNullOrWhiteSpace(triggerName))
            {
                throw new ArgumentException("Trigger name cannot be null or whitespace.", nameof(triggerName));
            }

            ArgumentNullException.ThrowIfNull(handler);
            _handlers[triggerName.Trim()] = handler;
        }

        public bool UnregisterHandler(string triggerName)
        {
            if (string.IsNullOrWhiteSpace(triggerName))
            {
                return false;
            }

            return _handlers.Remove(triggerName.Trim());
        }

        public bool HasHandler(string triggerName)
        {
            if (string.IsNullOrWhiteSpace(triggerName))
            {
                return false;
            }

            return _handlers.ContainsKey(triggerName.Trim());
        }

        public void SetFallbackHandler(Func<TriggerDefinition, TriggerRowContext, TriggerHandlerResult>? handler)
        {
            _fallbackHandler = handler;
        }

        public void SetWhenPredicateEvaluator(Func<string, TriggerRowContext, bool>? evaluator)
        {
            _whenEvaluator = evaluator;
        }

        public TriggerDispatchResult DispatchBefore(
            string tableName,
            TriggerEvent triggerEvent,
            IReadOnlyDictionary<string, object?>? oldRow,
            IDictionary<string, object?>? newRow,
            IReadOnlyCollection<string>? changedColumns = null,
            string? actor = null,
            int currentDepth = 0)
        {
            return DispatchCore(
                tableName,
                TriggerTiming.Before,
                triggerEvent,
                oldRow,
                newRow,
                changedColumns,
                actor,
                currentDepth,
                stopOnError: true);
        }

        public TriggerDispatchResult DispatchAfter(
            string tableName,
            TriggerEvent triggerEvent,
            IReadOnlyDictionary<string, object?>? oldRow,
            IReadOnlyDictionary<string, object?>? newRow,
            IReadOnlyCollection<string>? changedColumns = null,
            string? actor = null,
            int currentDepth = 0,
            bool stopOnError = false)
        {
            IDictionary<string, object?>? clonedNewRow = CloneRow(newRow);
            return DispatchCore(
                tableName,
                TriggerTiming.After,
                triggerEvent,
                oldRow,
                clonedNewRow,
                changedColumns,
                actor,
                currentDepth,
                stopOnError);
        }

        public TriggerDispatchResult DispatchRoundTrip(
            string tableName,
            TriggerEvent triggerEvent,
            IReadOnlyDictionary<string, object?>? oldRow,
            IDictionary<string, object?>? newRow,
            Action<IReadOnlyDictionary<string, object?>?> dmlAction,
            IReadOnlyCollection<string>? changedColumns = null,
            string? actor = null,
            int currentDepth = 0)
        {
            ArgumentNullException.ThrowIfNull(dmlAction);

            TriggerDispatchResult beforeResult = DispatchBefore(
                tableName,
                triggerEvent,
                oldRow,
                newRow,
                changedColumns,
                actor,
                currentDepth);

            if (beforeResult.Cancelled)
            {
                return beforeResult;
            }

            dmlAction(beforeResult.FinalNewRow);

            TriggerDispatchResult afterResult = DispatchAfter(
                tableName,
                triggerEvent,
                oldRow,
                beforeResult.FinalNewRow,
                changedColumns,
                actor,
                currentDepth,
                stopOnError: false);

            List<TriggerExecutionRecord> combined = new List<TriggerExecutionRecord>(
                beforeResult.Executed.Count + afterResult.Executed.Count);
            combined.AddRange(beforeResult.Executed);
            combined.AddRange(afterResult.Executed);

            return new TriggerDispatchResult(
                Cancelled: false,
                CancelReason: null,
                Executed: combined,
                FinalNewRow: beforeResult.FinalNewRow);
        }

        private TriggerDispatchResult DispatchCore(
            string tableName,
            TriggerTiming timing,
            TriggerEvent triggerEvent,
            IReadOnlyDictionary<string, object?>? oldRow,
            IDictionary<string, object?>? newRow,
            IReadOnlyCollection<string>? changedColumns,
            string? actor,
            int currentDepth,
            bool stopOnError)
        {
            if (currentDepth >= _maxRecursionDepth)
            {
                throw new InvalidOperationException(
                    $"Trigger recursion depth limit ({_maxRecursionDepth}) exceeded on table '{tableName}'.");
            }

            IReadOnlyList<TriggerDefinition> triggers = _store.GetMatchingTriggers(
                tableName,
                timing,
                triggerEvent,
                changedColumns);

            IDictionary<string, object?>? workingNewRow = timing == TriggerTiming.Before && newRow is not null
                ? new Dictionary<string, object?>(newRow, StringComparer.OrdinalIgnoreCase)
                : newRow;

            TriggerRowContext context = new TriggerRowContext(
                tableName,
                triggerEvent,
                oldRow,
                workingNewRow,
                changedColumns,
                actor,
                currentDepth + 1);

            List<TriggerExecutionRecord> executed = new List<TriggerExecutionRecord>();
            foreach (TriggerDefinition trigger in triggers)
            {
                if (!string.IsNullOrWhiteSpace(trigger.WhenPredicate) &&
                    _whenEvaluator is not null &&
                    !_whenEvaluator(trigger.WhenPredicate, context))
                {
                    continue;
                }

                Func<TriggerDefinition, TriggerRowContext, TriggerHandlerResult>? handler = ResolveHandler(trigger.Name);
                if (handler is null)
                {
                    continue;
                }

                Stopwatch sw = Stopwatch.StartNew();
                try
                {
                    TriggerHandlerResult result = handler(trigger, context);
                    sw.Stop();
                    executed.Add(new TriggerExecutionRecord(
                        trigger.Name,
                        timing,
                        triggerEvent,
                        tableName,
                        Succeeded: !result.Cancel,
                        Cancelled: result.Cancel,
                        CancelReason: result.CancelReason,
                        ErrorMessage: null,
                        Elapsed: sw.Elapsed,
                        Depth: context.Depth));

                    if (result.Cancel)
                    {
                        return new TriggerDispatchResult(
                            Cancelled: true,
                            CancelReason: result.CancelReason,
                            Executed: executed,
                            FinalNewRow: newRow is null
                                ? null
                                : new Dictionary<string, object?>(newRow, StringComparer.OrdinalIgnoreCase));
                    }
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    executed.Add(new TriggerExecutionRecord(
                        trigger.Name,
                        timing,
                        triggerEvent,
                        tableName,
                        Succeeded: false,
                        Cancelled: false,
                        CancelReason: null,
                        ErrorMessage: ex.Message,
                        Elapsed: sw.Elapsed,
                        Depth: context.Depth));

                    if (stopOnError)
                    {
                        throw;
                    }
                }
            }

            IReadOnlyDictionary<string, object?>? finalSnapshot = workingNewRow is null
                ? null
                : new Dictionary<string, object?>(workingNewRow, StringComparer.OrdinalIgnoreCase);

            return new TriggerDispatchResult(
                Cancelled: false,
                CancelReason: null,
                Executed: executed,
                FinalNewRow: finalSnapshot);
        }

        private Func<TriggerDefinition, TriggerRowContext, TriggerHandlerResult>? ResolveHandler(string triggerName)
        {
            if (_handlers.TryGetValue(triggerName, out Func<TriggerDefinition, TriggerRowContext, TriggerHandlerResult>? handler))
            {
                return handler;
            }

            return _fallbackHandler;
        }

        private static Dictionary<string, object?>? CloneRow(IReadOnlyDictionary<string, object?>? source)
        {
            return source is null
                ? null
                : new Dictionary<string, object?>(source, StringComparer.OrdinalIgnoreCase);
        }
    }
}
