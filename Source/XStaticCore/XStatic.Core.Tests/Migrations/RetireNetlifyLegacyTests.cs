using System.Collections.Generic;
using XStatic.Core.Deploy.Targets.Db;
using XStatic.Db;
using XStatic.Netlify;
using Xunit;

namespace XStatic.Core.Tests.Migrations
{
    public class RetireNetlifyLegacyTests
    {
        [Fact]
        public void ConvertTarget_MovesLegacyTargetOntoNetlifyDeployer()
        {
            var target = new DeploymentTargetDataModel
            {
                Id = 3,
                Name = "Live",
                DeployerDefinition = "netlify-legacy",
                Config = new Dictionary<string, string>
                {
                    ["NetlifyLegacy.PAT"] = "${env:XSTATIC_NETLIFY_TOKEN}",
                    ["NetlifyLegacy.SiteId"] = "site-123",
                },
            };

            MigrationRetireNetlifyLegacy.ConvertTarget(target);

            Assert.Equal(NetlifyDeployer.DeployerKey, target.DeployerDefinition);
            Assert.Equal("Live", target.Name);
            Assert.Equal(new Dictionary<string, string>
            {
                [NetlifyDeployerDefinition.FieldNames.PAT] = "${env:XSTATIC_NETLIFY_TOKEN}",
                [NetlifyDeployerDefinition.FieldNames.SiteId] = "site-123",
            }, target.Config);
            var deployer = new NetlifyDeployer(target.Config);
            Assert.NotNull(deployer);
        }

        [Fact]
        public void ConvertTarget_KeepsUnknownFields_AndCopesWithNoConfig()
        {
            var withExtra = new DeploymentTargetDataModel
            {
                DeployerDefinition = "netlify-legacy",
                Config = new Dictionary<string, string> { ["Something.Else"] = "kept" },
            };
            var withoutConfig = new DeploymentTargetDataModel { DeployerDefinition = "netlify-legacy" };

            MigrationRetireNetlifyLegacy.ConvertTarget(withExtra);
            MigrationRetireNetlifyLegacy.ConvertTarget(withoutConfig);

            Assert.Equal("kept", withExtra.Config["Something.Else"]);
            Assert.Equal("netlify", withoutConfig.DeployerDefinition);
            Assert.Null(withoutConfig.Config);
        }
    }
}
