using System;
using Microsoft.CodeAnalysis;

namespace ReadonlyDbContextGenerator.Diagnostics;

// Borrowed from: https://github.com/themidnightgospel/Imposter

internal static class CrashDiagnosticsReporter
{
    private const int MaxCrashDiagnosticLength = 2_000;

    /// <summary>
    /// Creates the <c>RDCTX002</c> diagnostic for an exception thrown while generating <paramref name="item"/>.
    /// The message includes the exception with its stack trace.
    /// </summary>
    internal static Diagnostic Create(Exception exception, string item, Location location)
    {
        return Diagnostic.Create(
            DiagnosticDescriptors.GeneratorCrash,
            location ?? Location.None,
            item,
            FormatCrashDiagnostic(exception));
    }

    private static string FormatCrashDiagnostic(Exception exception)
    {
        var details = exception.ToString().Replace("\r", " ").Replace("\n", " ");

        if (details.Length <= MaxCrashDiagnosticLength)
        {
            return details;
        }

        return $"{details.Substring(0, MaxCrashDiagnosticLength)}...";
    }
}
