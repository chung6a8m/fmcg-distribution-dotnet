using System.Runtime.ExceptionServices;

namespace FmcgDms.Demo;

// A failed Stop must never suppress owned Remove or receipt export. The caller
// rethrows a pre-existing journey failure; otherwise preserve the first phase failure.
internal static class OwnerPreparationFinalization
{
    internal static async Task Run(Exception? journeyFailure, Func<Task> stop,
        Func<Task> remove, Func<bool, Task> export, Action<string, string> secondary)
    {
        Exception? first = journeyFailure;
        await Attempt("Stop", stop);
        await Attempt("Remove", remove);
        await Attempt("export", () => export(first is null));
        if (journeyFailure is null && first is not null)
            ExceptionDispatchInfo.Capture(first).Throw();

        async Task Attempt(string phase, Func<Task> action)
        {
            try { await action(); }
            catch (Exception exception)
            {
                if (first is null) first = exception;
                else
                {
                    // A logging fault must not obscure the original failure either.
                    try { secondary(phase, exception.GetType().Name); }
                    catch (Exception) { }
                }
            }
        }
    }
}
