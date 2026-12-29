using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace PharmaFlow.Services;

internal static class WriteRetry
{
    // Only replay a whole operation with a durable business key.
    public static async Task<T> RunAsync<T>(DbContext db, Func<Task<T>> operation, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return await operation(); }
            catch (Exception ex) when (attempt < 2 && !token.IsCancellationRequested && IsRetryable(ex))
            {
                db.ChangeTracker.Clear();
                await Task.Delay(Random.Shared.Next(50, 150) * (attempt + 1), token);
            }
        }
    }

    private static bool IsRetryable(Exception error)
    {
        for (Exception? ex = error; ex != null; ex = ex.InnerException)
        {
            if (ex is TimeoutException or NpgsqlException { IsTransient: true } or
                PostgresException { SqlState: "40001" or "40P01" } or
                PostgresException { SqlState: "23505", ConstraintName: "ux_bill_checkout" })
                return true;
        }
        return false;
    }
}
