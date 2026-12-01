using Microsoft.CodeAnalysis;
using ReadonlyDbContextGenerator.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ReadonlyDbContextGenerator;

/// <summary>
/// Adds generated sources one item (an entity, a configuration, a context) at a time, so that a failure
/// while generating one item is reported for that item and does not remove the code of all the others.
/// An item is added as a whole or not at all: its sources are generated first and their hint names
/// checked before any of them is added, so a failing item never leaves a partial set of files behind.
/// </summary>
internal sealed class IsolatedSourceOutput
{
    private readonly Action<string, string> _addSource;
    private readonly Action<Diagnostic> _reportDiagnostic;
    private readonly HashSet<string> _hintNames = new(StringComparer.OrdinalIgnoreCase);

    public IsolatedSourceOutput(SourceProductionContext context)
        : this(context.AddSource, context.ReportDiagnostic)
    {
    }

    internal IsolatedSourceOutput(Action<string, string> addSource, Action<Diagnostic> reportDiagnostic)
    {
        _addSource = addSource;
        _reportDiagnostic = reportDiagnostic;
    }

    /// <summary>
    /// Generates the sources of one item and adds them, or reports <c>RDCTX002</c> at
    /// <paramref name="location"/> and adds nothing when generation throws.
    /// </summary>
    /// <param name="item">What is generated, for the diagnostic message, e.g. <c>entity 'Shop.Order'</c>.</param>
    public bool TryAdd(string item, Location location, Func<IEnumerable<(string HintName, string Source)>> generate)
    {
        try
        {
            var sources = generate().ToList();

            var batchHintNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (hintName, _) in sources)
            {
                if (_hintNames.Contains(hintName) || !batchHintNames.Add(hintName))
                {
                    throw new InvalidOperationException(
                        $"Another generated type already uses the source file name '{hintName}'.");
                }
            }

            foreach (var (hintName, source) in sources)
            {
                _addSource(hintName, source);
                _hintNames.Add(hintName);
            }

            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _reportDiagnostic(CrashDiagnosticsReporter.Create(exception, item, location));
            return false;
        }
    }
}
