using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Windows.Threading;
using PDM.Core;

namespace PDM;

/// <summary>
/// A line in the log whenever the window could do nothing else for half a second or longer, and what kept it busy: if PDM ever
/// feels stuck, the log says why. Costs two looks at the clock for each piece of work.
/// </summary>
internal static class Standstills
{
    private static readonly TimeSpan WorthALine = TimeSpan.FromSeconds(0.5);

    public static void Note(Dispatcher window)
    {
        // A question or a file dialog is one piece of work, too, but lets others run meanwhile: the window reacts.
        var running = new Stack<(long Began, bool LetsOthersRun)>();
        window.Hooks.OperationStarted += (_, _) =>
        {
            if (running.TryPop(out var outer)) running.Push(outer with { LetsOthersRun = true });
            running.Push((Stopwatch.GetTimestamp(), false));
        };
        window.Hooks.OperationCompleted += (_, e) =>
        {
            if (!running.TryPop(out var done) || done.LetsOthersRun) return;
            var took = Stopwatch.GetElapsedTime(done.Began);
            if (took >= WorthALine) Log.Warn($"The window stood still for {took.TotalSeconds:0.0} s: {NameOf(e.Operation)}");
        };
    }

    /// <summary>WPF keeps to itself what it runs. Work that the engine hands over is the argument of the call.</summary>
    private static string NameOf(DispatcherOperation operation)
    {
        static Delegate? Field(Type type, object of, string name) => type.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(of) as Delegate;
        var work = Field(typeof(DispatcherOperation), operation, "_args") ?? Field(typeof(DispatcherOperation), operation, "_method");
        if (work?.Target is DispatcherTimer timer) work = Field(typeof(DispatcherTimer), timer, "Tick") ?? work;
        return $"{work?.Target?.GetType() ?? work?.Method.DeclaringType}.{work?.Method.Name}";
    }
}
