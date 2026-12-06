namespace Showlist2026.Services
{
    /// <summary>
    /// In-process gates that stop background jobs from overlapping. Hangfire happily starts a
    /// recurring job while the previous run is still going (and the Admin page can start the
    /// same work by hand), which let two refreshes insert the same episodes twice, or two
    /// directory scans add duplicate TouchFiles and send duplicate notifications.
    /// Registered as a singleton so the scheduler and the Admin page share the same gates.
    /// </summary>
    public sealed class JobLocks
    {
        /// <summary>Jobs that rewrite show/episode data from TVMaze.</summary>
        public SemaphoreSlim ShowData { get; } = new(1, 1);

        /// <summary>Jobs that scan or move files in the TV directories.</summary>
        public SemaphoreSlim Files { get; } = new(1, 1);
    }
}
