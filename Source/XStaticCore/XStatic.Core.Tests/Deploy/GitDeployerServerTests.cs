using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LibGit2Sharp;
using XStatic.Git;
using Xunit;

namespace XStatic.Core.Tests.Deploy
{
    /// <summary>
    /// Runs the real Git deployer against a real Git server over HTTP, covering what the on-disk remotes in
    /// <see cref="GitDeployerTests"/> can't: signing in, server errors and refused pushes.
    /// </summary>
    public sealed class GitDeployerServerTests : IAsyncLifetime
    {
        private const string RepositoryName = "site.git";

        private readonly string _root = Path.Combine(Path.GetTempPath(), "xstatic-git-http-" + Guid.NewGuid().ToString("N"));
        private readonly string _site;
        private GitTestServer _server = null!;

        public GitDeployerServerTests() => _site = Path.Combine(_root, "output", "1");

        public async Task InitializeAsync()
        {
            _server = await GitTestServer.StartAsync();
            Repository.Init(_server.PathOf(RepositoryName), isBare: true);
            using var bare = new Repository(_server.PathOf(RepositoryName));
            bare.Refs.UpdateTarget("HEAD", "refs/heads/main");
            CommitOnRemote("README.md", "readme");

            Directory.CreateDirectory(Path.Combine(_site, "about"));
            File.WriteAllText(Path.Combine(_site, "index.html"), "home");
            File.WriteAllText(Path.Combine(_site, "about", "index.html"), "about");
        }

        public async Task DisposeAsync()
        {
            await _server.DisposeAsync();
            try
            {
                foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(_root, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // It's in the temp folder, so leave it.
            }
        }

        private sealed class TestDeployer(Dictionary<string, string> parameters) : GitDeployer(parameters)
        {
            public int Pauses { get; private set; }

            /// <summary>Runs between the fetch and the push.</summary>
            public Action? AfterSync { get; init; }

            protected override void Pause(TimeSpan delay) => Pauses++;

            public override void SyncWithRemote(string folderPath, string branch)
            {
                base.SyncWithRemote(folderPath, branch);
                AfterSync?.Invoke();
            }
        }

        private TestDeployer NewDeployer(string password = GitTestServer.Password, Action? afterSync = null, string? url = null)
            => new(new Dictionary<string, string>
            {
                [GitDeployerDefinition.FieldNames.RemoteUrl] = url ?? _server.UrlOf(RepositoryName),
                [GitDeployerDefinition.FieldNames.Email] = "xstatic@example.com",
                [GitDeployerDefinition.FieldNames.Username] = GitTestServer.Username,
                [GitDeployerDefinition.FieldNames.Password] = password,
                [GitDeployerDefinition.FieldNames.Branch] = "main",
            })
            { AfterSync = afterSync };

        /// <summary>Adds a file to main on the server, as someone else pushing would.</summary>
        private void CommitOnRemote(string path, string contents, Mode mode = Mode.NonExecutableFile)
        {
            using var bare = new Repository(_server.PathOf(RepositoryName));
            using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(contents));
            var parent = bare.Branches["main"]?.Tip;
            var tree = parent == null ? new TreeDefinition() : TreeDefinition.From(parent);
            tree.Add(path, bare.ObjectDatabase.CreateBlob(stream), mode);
            var sig = new Signature("someone", "someone@example.com", DateTimeOffset.Now);
            var commit = bare.ObjectDatabase.CreateCommit(sig, sig, "Add " + path, bare.ObjectDatabase.CreateTree(tree),
                parent == null ? Array.Empty<Commit>() : new[] { parent }, false);
            bare.Refs.Add("refs/heads/main", commit.Id, allowOverwrite: true);
        }

        private string? RemoteFile(string path)
        {
            using var bare = new Repository(_server.PathOf(RepositoryName));
            return (bare.Branches["main"].Tip[path]?.Target as Blob)?.GetContentText();
        }

        [GitInstalledFact]
        public async Task Deploy_SignsInAndPushesTheSite()
        {
            var first = await NewDeployer().DeployWholeSite(_site);
            Assert.True(first.WasSuccessful, first.Exception?.ToString());
            File.WriteAllText(Path.Combine(_site, "index.html"), "home v2");
            File.Delete(Path.Combine(_site, "about", "index.html"));

            var second = await NewDeployer().DeployWholeSite(_site);

            Assert.True(second.WasSuccessful, second.Exception?.ToString());
            Assert.True(_server.AuthenticatedRequests > 0);
            Assert.Equal("home v2", RemoteFile("index.html"));
            Assert.Null(RemoteFile("about/index.html"));
            Assert.Equal("readme", RemoteFile("README.md"));
        }

        /// <summary>
        /// Starts the output folder's repository with Git's core.symlinks setting on or off, whatever this machine uses.
        /// </summary>
        private void InitSiteRepository(bool symbolicLinks)
        {
            Repository.Init(_site);
            using var repo = new Repository(_site);
            repo.Config.Set("core.symlinks", symbolicLinks, ConfigurationLevel.Local);
        }

        [GitInstalledTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task GeneratedFileInPlaceOfARemoteLink_IsPublished(bool symbolicLinks)
        {
            CommitOnRemote("latest", "README.md", Mode.SymbolicLink);
            InitSiteRepository(symbolicLinks);
            File.WriteAllText(Path.Combine(_site, "latest"), "generated");

            var result = await NewDeployer().DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString());
            Assert.Equal("generated", RemoteFile("latest"));
            using var bare = new Repository(_server.PathOf(RepositoryName));
            Assert.Equal(Mode.NonExecutableFile, bare.Branches["main"].Tip["latest"].Mode);
            Assert.Equal("readme", RemoteFile("README.md"));
        }

        [GitInstalledTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FirstDeploy_KeepsRemoteLinksAndExecutableFilesAsTheyAre(bool symbolicLinks)
        {
            InitSiteRepository(symbolicLinks);
            CommitOnRemote("tools/build.sh", "#!/bin/sh\n", Mode.ExecutableFile);
            CommitOnRemote("latest", "README.md", Mode.SymbolicLink);

            var result = await NewDeployer().DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString());
            Assert.Equal("home", RemoteFile("index.html"));
            using var bare = new Repository(_server.PathOf(RepositoryName));
            var tip = bare.Branches["main"].Tip;
            Assert.Equal(Mode.ExecutableFile, tip["tools/build.sh"].Mode);
            Assert.Equal(Mode.SymbolicLink, tip["latest"].Mode);
            Assert.Equal("README.md", RemoteFile("latest"));
        }

        [GitInstalledFact]
        public async Task WrongToken_ReturnsAnErrorWithoutTheToken_AndTheNextDeployKeepsRemoteFiles()
        {
            var result = await NewDeployer("wrong-token").DeployWholeSite(_site);

            Assert.False(result.WasSuccessful);
            Assert.DoesNotContain("wrong-token", result.Exception?.ToString());
            Assert.Null(RemoteFile("index.html"));
            Assert.Equal("home", File.ReadAllText(Path.Combine(_site, "index.html")));

            var corrected = await NewDeployer().DeployWholeSite(_site);

            Assert.True(corrected.WasSuccessful, corrected.Exception?.ToString());
            Assert.Equal("home", RemoteFile("index.html"));
            Assert.Equal("readme", RemoteFile("README.md"));
        }

        [GitInstalledFact]
        public async Task ServerUnavailableOnce_IsRetriedAndKeepsRemoteFiles()
        {
            _server.FailNextRequests(1);
            var deployer = NewDeployer();

            var result = await deployer.DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString());
            Assert.Equal(1, deployer.Pauses);
            Assert.Equal("home", RemoteFile("index.html"));
            Assert.Equal("readme", RemoteFile("README.md"));
        }

        [GitInstalledFact]
        public async Task SomeoneElsePushesDuringADeploy_FailsWithoutLosingTheirCommit_AndTheNextDeployWorks()
        {
            var result = await NewDeployer(afterSync: () => CommitOnRemote("theirs.txt", "theirs")).DeployWholeSite(_site);

            Assert.False(result.WasSuccessful);
            Assert.Equal("theirs", RemoteFile("theirs.txt"));
            Assert.Null(RemoteFile("index.html"));

            var retry = await NewDeployer().DeployWholeSite(_site);

            Assert.True(retry.WasSuccessful, retry.Exception?.ToString());
            Assert.Equal("home", RemoteFile("index.html"));
        }

        [GitInstalledFact]
        public async Task ServerRefusesTheBranch_IsReportedAsAFailure()
        {
            _server.RefusePushes(RepositoryName);

            var result = await NewDeployer().DeployWholeSite(_site);

            Assert.False(result.WasSuccessful);
            Assert.Contains("refs/heads/main", result.Exception?.Message);
            Assert.Null(RemoteFile("index.html"));
        }

        [GitInstalledTheory]
        [InlineData("127.0.0.1")]
        [InlineData("LOCALHOST")]
        public async Task ChangingOnlyTheCredentialsInTheUrl_IsNotANewRepository(string host)
        {
            var plainUrl = _server.UrlOf(RepositoryName).Replace("127.0.0.1", host);
            Assert.True((await NewDeployer(url: plainUrl).DeployWholeSite(_site)).WasSuccessful);
            File.Delete(Path.Combine(_site, "about", "index.html"));
            var url = plainUrl.Replace("://", $"://{GitTestServer.Username}:{GitTestServer.Password}@");

            var result = await NewDeployer(url: url).DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString());
            Assert.Null(RemoteFile("about/index.html"));
        }

        [GitInstalledFact]
        public async Task ServerStaysUnavailable_FailsAfterThreeAttempts_AndTheNextDeployKeepsRemoteFiles()
        {
            _server.FailNextRequests(3);
            var deployer = NewDeployer();

            var result = await deployer.DeployWholeSite(_site);

            Assert.False(result.WasSuccessful);
            Assert.Equal(2, deployer.Pauses);
            Assert.Null(RemoteFile("index.html"));

            var next = await NewDeployer().DeployWholeSite(_site);

            Assert.True(next.WasSuccessful, next.Exception?.ToString());
            Assert.Equal("readme", RemoteFile("README.md"));
        }
    }
}
