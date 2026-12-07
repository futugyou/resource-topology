namespace Courtyard.Core.Common;

public interface IResettable
{
    /// <summary>
    /// Throw to refuse an emulator-wide reset.
    /// </summary>
    ValueTask CheckResetAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    /// <summary>
    /// Release reservations made by CheckResetAsync.
    /// </summary>
    ValueTask CancelResetCheckAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    /// <summary>
    /// Stop accepting work and drain active writes.
    /// </summary>
    ValueTask BeforeResetAsync(CancellationToken token = default) => ValueTask.CompletedTask;

    /// <summary>
    /// Clear runtime state and recreate bootstrap data.
    /// </summary>
    ValueTask ClearAsync(CancellationToken token = default);

    /// <summary>
    /// Resume after reset, including when reset failed.
    /// </summary>
    ValueTask AfterResetAsync(CancellationToken token = default) => ValueTask.CompletedTask;
}