using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Umbraco.Cms.Tests.Common.Testing;
using Umbraco.Cms.Tests.Integration.Testing;
using XStatic.Core.App;
using XStatic.Security;

namespace XStatic.IntegrationTests
{
    /// <summary>
    /// Creates the xStatic user groups with Umbraco's real services while saves fail with SQLite's "database is locked".
    /// </summary>
    [TestFixture]
    [UmbracoTest(Database = UmbracoTestOptions.Database.NewSchemaPerTest)]
    public class AddXStaticRolesTests : UmbracoIntegrationTest
    {
        private static readonly string[] BothGroups = { XStaticRoles.XStaticAdminGroup, XStaticRoles.XStaticNormalUserGroup };

        /// <summary>Called inside Umbraco's scope before each save, with what is being saved. Throw to fail the save.</summary>
        private static Action<string> _onSaving = _ => { };

        private IUserGroupService UserGroups => GetRequiredService<IUserGroupService>();

        protected override void CustomTestSetup(IUmbracoBuilder builder)
        {
            builder.AddNotificationHandler<UserGroupSavingNotification, SavingHandler>();
            builder.AddNotificationHandler<UserSavingNotification, SavingHandler>();
        }

        [TearDown]
        public void ResetSaving() => _onSaving = _ => { };

        [TestCase("create xStaticAdmin")]
        [TestCase("update xStaticAdmin")]
        [TestCase("save user")]
        public async Task LockedOnce_RetryFinishesBothGroups(string lockedStep)
        {
            var failed = false;
            _onSaving = step =>
            {
                if (step == lockedStep && !failed)
                {
                    failed = true;
                    throw DatabaseIsLocked();
                }
            };

            await RunHandler();

            Assert.That(failed, Is.True, "The step under test never ran.");
            await AssertComplete(BothGroups);
        }

        [Test]
        public async Task AlwaysLockedForOneGroup_DoesNotThrow_AndCompletesTheOther_AndNextStartFinishes()
        {
            _onSaving = step =>
            {
                if (step == "update xStaticAdmin")
                {
                    throw DatabaseIsLocked();
                }
            };

            await RunHandler();

            await AssertComplete(XStaticRoles.XStaticNormalUserGroup);
            var admin = await UserGroups.GetAsync(XStaticRoles.XStaticAdminGroup);
            Assert.That(admin.AllowedSections, Does.Not.Contain("xStatic.Section"));

            _onSaving = _ => { };
            await RunHandler();

            await AssertComplete(BothGroups);
        }

        private static SqliteException DatabaseIsLocked() => new("SQLite Error 5: 'database is locked'.", 5);

        private Task RunHandler() => new AddXStaticRolesNotificationHandler(
            GetRequiredService<IRuntimeState>(),
            Options.Create(new XStaticGlobalSettings { UseXStaticUserRoles = true, RoleCreationUseRootUser = true }),
            GetRequiredService<IUserService>(),
            UserGroups,
            GetRequiredService<IShortStringHelper>(),
            NullLogger<AddXStaticRolesNotificationHandler>.Instance)
            .HandleAsync(new UmbracoApplicationStartedNotification(false), CancellationToken.None);

        private async Task AssertComplete(params string[] aliases)
        {
            foreach (var alias in aliases)
            {
                var group = await UserGroups.GetAsync(alias);
                Assert.That(group, Is.Not.Null, alias);
                Assert.That(group.AllowedSections, Does.Contain("xStatic.Section"), alias);
                var members = GetRequiredService<IUserService>().GetAllInGroup(group.Id);
                Assert.That(members.Select(u => u.Id), Does.Contain(-1), alias);
            }
        }

        private class SavingHandler : INotificationHandler<UserGroupSavingNotification>, INotificationHandler<UserSavingNotification>
        {
            public void Handle(UserGroupSavingNotification notification)
            {
                foreach (var group in notification.SavedEntities)
                {
                    _onSaving($"{(group.HasIdentity ? "update" : "create")} {group.Alias}");
                }
            }

            public void Handle(UserSavingNotification notification) => _onSaving("save user");
        }
    }
}
