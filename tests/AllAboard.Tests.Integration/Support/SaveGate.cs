using Microsoft.EntityFrameworkCore.Diagnostics;

namespace AllAboard.Tests.Integration.Support;

/// <summary>
/// Makes saves overlap for certain. It holds each one until all the expected saves are ready, by which time each has
/// loaded what it is about to change.
/// </summary>
public sealed class SaveGate : SaveChangesInterceptor
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    private int _expected;
    private TaskCompletionSource? _opened;

    /// <summary>Holds the next saves until there are this many. Later ones go straight through.</summary>
    public void HoldNext(int saves)
    {
        _expected = saves;
        _opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (_opened is not null)
        {
            if (Interlocked.Decrement(ref _expected) == 0)
            {
                _opened.SetResult();
            }

            await _opened.Task.WaitAsync(_timeout, cancellationToken);
        }

        return result;
    }
}
