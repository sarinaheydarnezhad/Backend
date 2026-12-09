namespace Cent.Module;

internal static class CentAttemptTiming
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(15);

    internal static void StartPaused(CentAttempt attempt)
    {
        attempt.TimedDeadline = Deadline(attempt);
        attempt.TimingLeaseUntil = attempt.CreatedAt;
    }

    internal static DateTimeOffset Deadline(CentAttempt attempt) =>
        attempt.TimedDeadline ?? attempt.CreatedAt.AddMinutes(attempt.DurationMinutes);

    internal static DateTimeOffset Clock(CentAttempt attempt, DateTimeOffset now) =>
        attempt.TimingLeaseUntil is { } until && until < now ? until : now;

    internal static bool IsExpired(CentAttempt attempt, DateTimeOffset now) => Deadline(attempt) <= Clock(attempt, now);

    internal static object Observe(CentAttempt attempt, DateTimeOffset now) => new {
        remainingMilliseconds = Math.Max(0, (Deadline(attempt) - Clock(attempt, now)).TotalMilliseconds),
        running = attempt.TimingLeaseId is not null && attempt.TimingLeaseUntil > now && !IsExpired(attempt, now)
    };

    internal static void Change(CentAttempt attempt, Guid leaseId, string action, DateTimeOffset now)
    {
        if (IsExpired(attempt, now)) return;
        if (action == "resume") {
            attempt.TimedDeadline = Deadline(attempt) + (now - Clock(attempt, now));
            attempt.TimingLeaseId = leaseId;
            attempt.TimingLeaseUntil = now + LeaseDuration;
        } else if (attempt.TimingLeaseId == leaseId && attempt.TimingLeaseUntil > now) {
            attempt.TimingLeaseUntil = action == "pause" ? now : now + LeaseDuration;
            if (action == "pause") attempt.TimingLeaseId = null;
        } else if (action == "heartbeat") {
            throw new CentException(409, "exam_presence_changed", "برای ادامه، زمان آزمون را دوباره همگام کنید.");
        }
    }
}
