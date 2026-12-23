using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using XStatic.Utilities;
using Xunit;

namespace XStatic.Core.Tests.Utilities
{
    public class DatabaseRetryHelperTests
    {
        private const string Busy = "SQLite Error 5: 'database is locked'.";
        private const string Locked = "SQLite Error 6: 'database table is locked: umbracoUserGroup'.";

        /// <summary>Runs an action that throws <paramref name="exception"/> the first <paramref name="failures"/> times.</summary>
        private static async Task<(int Calls, Exception? Thrown)> Run(Exception exception, int failures, int maxRetries = 3)
        {
            var calls = 0;
            var thrown = await Record.ExceptionAsync(() => DatabaseRetryHelper.ExecuteWithRetryAsync(
                () => ++calls <= failures ? Task.FromException(exception) : Task.CompletedTask,
                NullLogger.Instance,
                "test",
                maxRetries,
                delayMilliseconds: 1));

            return (calls, thrown);
        }

        [Theory]
        [InlineData(Busy)]
        [InlineData(Locked)]
        [InlineData("SQLite Error 6: 'database schema is locked: main'.")]
        [InlineData("database is locked")]
        [InlineData("database table is locked")]
        public async Task LockedDatabase_IsRetriedUntilItSucceeds(string message)
        {
            var (calls, thrown) = await Run(new Exception(message), failures: 2);

            Assert.Null(thrown);
            Assert.Equal(3, calls);
        }

        [Fact]
        public async Task LockedDatabase_InInnerException_IsRetried()
        {
            var (calls, thrown) = await Run(new InvalidOperationException("outer", new Exception(Busy)), failures: 1);

            Assert.Null(thrown);
            Assert.Equal(2, calls);
        }

        [Fact]
        public async Task LockedDatabase_AnywhereInAggregateException_IsRetried()
        {
            var (calls, thrown) = await Run(new AggregateException(new Exception("other"), new Exception(Busy)), failures: 1);

            Assert.Null(thrown);
            Assert.Equal(2, calls);
        }

        [Theory]
        [InlineData("Object reference not set to an instance of an object.")]
        [InlineData("SQLite Error 1: 'no such table: umbracoUserGroup'.")]
        [InlineData("SQLite Error 19: 'UNIQUE constraint failed: umbracoUserGroup.userGroupAlias'.")]
        public async Task UnrelatedError_IsRethrownWithoutRetrying(string message)
        {
            var exception = new Exception(message);

            var (calls, thrown) = await Run(exception, failures: 1);

            Assert.Same(exception, thrown);
            Assert.Equal(1, calls);
        }

        [Theory]
        [InlineData(Busy)]
        [InlineData(Locked)]
        public async Task LockedDatabase_WhenRetriesRunOut_RethrowsTheOriginalException(string message)
        {
            var exception = new Exception(message);

            var (calls, thrown) = await Run(exception, failures: int.MaxValue, maxRetries: 2);

            Assert.Same(exception, thrown);
            Assert.Equal(3, calls); // the first attempt and two retries
        }
    }
}
