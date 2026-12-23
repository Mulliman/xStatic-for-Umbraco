using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace XStatic.Utilities
{
    public static class DatabaseRetryHelper
    {
        // This project doesn't reference Microsoft.Data.Sqlite, so SqliteException.SqliteErrorCode isn't available.
        // The exception's message contains the code though, for example "SQLite Error 5: 'database is locked'."
        private static readonly string[] LockedMessages =
        {
            "SQLite Error 5:", // SQLITE_BUSY: another connection is using the database
            "SQLite Error 6:", // SQLITE_LOCKED: a conflict within a shared cache
            "database is locked",
            "database table is locked",
        };

        public static async Task ExecuteWithRetryAsync(
            Func<Task> action,
            ILogger logger,
            string operationName,
            int maxRetries = 3,
            int delayMilliseconds = 1000)
        {
            int retries = maxRetries;
            while (true)
            {
                try
                {
                    await action();
                    return;
                }
                catch (Exception ex)
                {
                    if (retries > 0 && IsDatabaseLocked(ex))
                    {
                        logger.LogWarning(ex, "xStatic - Database locked during {OperationName}. Retrying in {Delay}ms... (Retries left: {Retries})", operationName, delayMilliseconds, retries);
                        retries--;
                        await Task.Delay(delayMilliseconds);
                    }
                    else
                    {
                        logger.LogError(ex, "xStatic - Failed to complete {OperationName}.", operationName);
                        throw;
                    }
                }
            }
        }

        private static bool IsDatabaseLocked(Exception ex)
        {
            // ToString() includes the inner exceptions, and all of them for an AggregateException.
            var text = ex.ToString();
            return LockedMessages.Any(message => text.Contains(message, StringComparison.OrdinalIgnoreCase));
        }
    }
}
