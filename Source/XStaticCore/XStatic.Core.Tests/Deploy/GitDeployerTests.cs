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
    /// Runs the Git deployer against a bare repository on disk, so clone, commit and push are real git operations.
    /// </summary>
    public sealed class GitDeployerTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "xstatic-git-" + Guid.NewGuid().ToString("N"));
        private readonly string _remote;
        private readonly string _site;

        public GitDeployerTests()
        {
            _remote = Path.Combine(_root, "remote.git");
            _site = Path.Combine(_root, "output", "1");
            Repository.Init(_remote, isBare: true);
        }

        public void Dispose()
        {
            try
            {
                // Git marks object files read-only, which stops Directory.Delete.
                foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(_root, recursive: true);
            }
            catch { /* best effort */ }
        }

        private NoPauseGitDeployer NewDeployer(string branch, string? remote = null) => new(new Dictionary<string, string>
        {
            [GitDeployerDefinition.FieldNames.RemoteUrl] = remote ?? _remote,
            [GitDeployerDefinition.FieldNames.Email] = "xstatic@example.com",
            [GitDeployerDefinition.FieldNames.Username] = "xstatic",
            [GitDeployerDefinition.FieldNames.Password] = "unused-for-local-remotes",
            [GitDeployerDefinition.FieldNames.Branch] = branch,
        });

        /// <summary>Records the pauses between sync attempts instead of sleeping.</summary>
        private sealed class NoPauseGitDeployer(Dictionary<string, string> parameters) : GitDeployer(parameters)
        {
            public List<TimeSpan> Pauses { get; } = new();

            public Action? OnPause { get; set; }

            protected override void Pause(TimeSpan delay)
            {
                Pauses.Add(delay);
                OnPause?.Invoke();
            }
        }

        /// <summary>Gives the remote a first commit on main, like a new GitHub repository with a README.</summary>
        private void SeedRemote()
        {
            var seed = Path.Combine(_root, "seed");
            Repository.Init(seed);
            using var repo = new Repository(seed);
            File.WriteAllText(Path.Combine(seed, "README.md"), "readme");
            Commands.Stage(repo, "*");
            var sig = new Signature("seed", "seed@example.com", DateTimeOffset.Now);
            var commit = repo.Commit("Initial commit", sig, sig);
            if (repo.Branches["main"] == null)
            {
                repo.CreateBranch("main", commit);
            }

            repo.Network.Remotes.Add("origin", _remote);
            repo.Network.Push(repo.Network.Remotes["origin"], "refs/heads/main:refs/heads/main");
            using var bare = new Repository(_remote);
            bare.Refs.UpdateTarget("HEAD", "refs/heads/main");
        }

        private void WriteSiteFile(string relativePath, string contents)
        {
            var path = Path.Combine(_site, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, contents);
        }

        private Dictionary<string, string> RemoteFiles(string branch)
        {
            using var bare = new Repository(_remote);
            var tip = bare.Branches[branch]?.Tip ?? throw new InvalidOperationException($"Remote has no branch {branch}.");

            return Walk(tip.Tree, "").ToDictionary(e => e.Path, e => e.Contents);

            static IEnumerable<(string Path, string Contents)> Walk(Tree tree, string prefix)
            {
                foreach (var entry in tree)
                {
                    var path = prefix + entry.Name;
                    if (entry.TargetType == TreeEntryTargetType.Tree)
                    {
                        foreach (var child in Walk((Tree)entry.Target, path + "/")) yield return child;
                    }
                    else
                    {
                        yield return (path, ((Blob)entry.Target).GetContentText());
                    }
                }
            }
        }

        [Fact]
        public async Task FirstDeploy_ClonesRemoteCommitsSiteAndPushes()
        {
            SeedRemote();
            WriteSiteFile("index.html", "home");
            WriteSiteFile("about/index.html", "about");

            var result = await NewDeployer("main").DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            var files = RemoteFiles("main");
            Assert.Equal("home", files["index.html"]);
            Assert.Equal("about", files["about/index.html"]);
            Assert.Equal("readme", files["README.md"]);
            Assert.True(Repository.IsValid(_site), "the output folder is now a clone, ready for the next deploy");
        }

        [Fact]
        public async Task SecondDeploy_PushesChangesAndDeletions()
        {
            SeedRemote();
            WriteSiteFile("index.html", "v1");
            WriteSiteFile("old.html", "old");
            Assert.True((await NewDeployer("main").DeployWholeSite(_site)).WasSuccessful);

            WriteSiteFile("index.html", "v2");
            File.Delete(Path.Combine(_site, "old.html"));
            var result = await NewDeployer("main").DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            var files = RemoteFiles("main");
            Assert.Equal("v2", files["index.html"]);
            Assert.False(files.ContainsKey("old.html"));
        }

        [Fact]
        public async Task DeployToNewBranch_CreatesAndPushesThatBranch()
        {
            SeedRemote();
            WriteSiteFile("index.html", "pages");

            var result = await NewDeployer("gh-pages").DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            Assert.Equal("pages", RemoteFiles("gh-pages")["index.html"]);
            Assert.False(RemoteFiles("main").ContainsKey("index.html"), "main is left alone");
        }

        [Fact]
        public async Task FirstDeploy_ToEmptyRemote_PushesSite()
        {
            WriteSiteFile("index.html", "home");

            var result = await NewDeployer("main").DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            Assert.Equal("home", RemoteFiles("main")["index.html"]);
        }

        [Fact]
        public async Task UnreachableRemote_ReturnsErrorAndKeepsGeneratedFiles()
        {
            WriteSiteFile("index.html", "home");
            var deployer = NewDeployer("main", Path.Combine(_root, "does-not-exist.git"));

            var result = await deployer.DeployWholeSite(_site);

            Assert.False(result.WasSuccessful);
            Assert.NotNull(result.Exception);
            Assert.Equal("home", File.ReadAllText(Path.Combine(_site, "index.html")));
            Assert.Equal(new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5) }, deployer.Pauses);
        }

        [Fact]
        public async Task UnreachableRemote_LeavesAWorkingRepositoryInPlace()
        {
            SeedRemote();
            WriteSiteFile("index.html", "v1");
            Assert.True((await NewDeployer("main").DeployWholeSite(_site)).WasSuccessful);
            var head = HeadSha(_site);

            var result = await NewDeployer("main", Path.Combine(_root, "does-not-exist.git")).DeployWholeSite(_site);

            Assert.False(result.WasSuccessful);
            Assert.Equal(head, HeadSha(_site));
            Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(_site)!, "*_broken-git-*"));
        }

        [Fact]
        public async Task StaleRepository_CatchesUpInsteadOfBeingRejected()
        {
            // Two servers (or deployment slots) each have their own output folder, deploying to one branch.
            SeedRemote();
            WriteSiteFile("index.html", "a1");
            Assert.True((await NewDeployer("main").DeployWholeSite(_site)).WasSuccessful);

            var other = Path.Combine(_root, "other-server", "1");
            Directory.CreateDirectory(other);
            File.WriteAllText(Path.Combine(other, "index.html"), "b1");
            File.WriteAllText(Path.Combine(other, "b-only.html"), "b");
            Assert.True((await NewDeployer("main").DeployWholeSite(other)).WasSuccessful);
            var otherTip = RemoteTipSha("main");

            WriteSiteFile("index.html", "a2");
            var result = await NewDeployer("main").DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            var files = RemoteFiles("main");
            Assert.Equal("a2", files["index.html"]);
            Assert.False(files.ContainsKey("b-only.html"), "the output folder decides what is published");
            Assert.Equal(otherTip, RemoteParentSha("main"));
        }

        [Fact]
        public async Task ExistingBranchThatIsNotTheDefault_IsUpdated()
        {
            SeedRemote();

            // gh-pages now exists on the remote with commits main doesn't have.
            var first = Path.Combine(_root, "first", "1");
            Directory.CreateDirectory(first);
            File.WriteAllText(Path.Combine(first, "index.html"), "pages v1");
            Assert.True((await NewDeployer("gh-pages").DeployWholeSite(first)).WasSuccessful);

            WriteSiteFile("index.html", "pages v2");
            var result = await NewDeployer("gh-pages").DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            Assert.Equal("pages v2", RemoteFiles("gh-pages")["index.html"]);
            Assert.False(RemoteFiles("main").ContainsKey("index.html"));
        }

        [Fact]
        public async Task CnameAddedOnTheRemote_IsKept()
        {
            SeedRemote();
            WriteSiteFile("index.html", "v1");
            Assert.True((await NewDeployer("main").DeployWholeSite(_site)).WasSuccessful);

            // The host adds CNAME to the branch, as GitHub Pages does when a custom domain is set.
            var host = Path.Combine(_root, "host");
            Repository.Clone(_remote, host);
            using (var repo = new Repository(host))
            {
                File.WriteAllText(Path.Combine(host, "CNAME"), "www.example.com");
                Commands.Stage(repo, "CNAME");
                var sig = new Signature("host", "host@example.com", DateTimeOffset.Now);
                repo.Commit("Create CNAME", sig, sig);
                repo.Network.Push(repo.Network.Remotes["origin"], "refs/heads/main:refs/heads/main");
            }

            WriteSiteFile("index.html", "v2");
            var result = await NewDeployer("main").DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            var files = RemoteFiles("main");
            Assert.Equal("www.example.com", files["CNAME"]);
            Assert.Equal("v2", files["index.html"]);
        }

        [Fact]
        public async Task CorruptedRemoteTrackingRef_IsRepairedAndTheSiteDeployed()
        {
            SeedRemote();
            WriteSiteFile("index.html", "v1");
            Assert.True((await NewDeployer("main").DeployWholeSite(_site)).WasSuccessful);
            File.WriteAllText(Path.Combine(_site, ".git", "refs", "remotes", "origin", "main"), "not a sha");

            WriteSiteFile("index.html", "v2");
            var deployer = NewDeployer("main");
            var result = await deployer.DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            Assert.Equal("v2", RemoteFiles("main")["index.html"]);
            Assert.Equal(2, deployer.Pauses.Count);
            Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(_site)!, "*_broken-git-*"));
        }

        [Fact]
        public async Task GitFolderThatIsNoLongerARepository_IsRebuilt()
        {
            SeedRemote();
            WriteSiteFile("index.html", "v1");
            Assert.True((await NewDeployer("main").DeployWholeSite(_site)).WasSuccessful);
            var before = RemoteTipSha("main");
            File.WriteAllText(Path.Combine(_site, ".git", "HEAD"), "garbage");

            WriteSiteFile("index.html", "v2");
            var result = await NewDeployer("main").DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            Assert.Equal("v2", RemoteFiles("main")["index.html"]);
            Assert.Equal(before, RemoteParentSha("main"));
        }

        [Fact]
        public async Task ChangedRemoteUrl_IsFollowed()
        {
            SeedRemote();
            WriteSiteFile("index.html", "home");
            Assert.True((await NewDeployer("main").DeployWholeSite(_site)).WasSuccessful);

            var moved = Path.Combine(_root, "moved.git");
            Repository.Init(moved, isBare: true);
            var result = await NewDeployer("main", moved).DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            using var bare = new Repository(moved);
            Assert.Equal("home", ((Blob)bare.Branches["main"].Tip["index.html"].Target).GetContentText());
        }

        [Fact]
        public async Task FirstDeploy_KeepsRemoteFilesInSubfoldersThatTheSiteDoesNotHave()
        {
            SeedRemote();
            var seed = Path.Combine(_root, "seed");
            using (var repo = new Repository(seed))
            {
                Directory.CreateDirectory(Path.Combine(seed, "docs"));
                File.WriteAllText(Path.Combine(seed, "docs", "notes.md"), "notes");
                Commands.Stage(repo, "*");
                var sig = new Signature("seed", "seed@example.com", DateTimeOffset.Now);
                repo.Commit("Add notes", sig, sig);
                repo.Network.Push(repo.Network.Remotes["origin"], repo.Head.CanonicalName + ":refs/heads/main");
            }

            WriteSiteFile("index.html", "home");
            var result = await NewDeployer("main").DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            Assert.Equal("notes", RemoteFiles("main")["docs/notes.md"]);
            Assert.Equal("home", RemoteFiles("main")["index.html"]);
        }

        [Fact]
        public async Task FirstDeploy_WhenTheFirstFetchFails_KeepsFilesOnlyTheRemoteHas()
        {
            SeedRemote();
            var offline = _remote + ".offline";
            Directory.Move(_remote, offline);
            WriteSiteFile("index.html", "home");
            var deployer = NewDeployer("main");
            deployer.OnPause = () =>
            {
                // The remote is reachable again by the first retry.
                if (Directory.Exists(offline)) Directory.Move(offline, _remote);
            };

            var result = await deployer.DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            Assert.Single(deployer.Pauses);
            var files = RemoteFiles("main");
            Assert.Equal("home", files["index.html"]);
            Assert.Contains("README.md", files.Keys);
        }

        [Fact]
        public async Task FirstDeploy_AfterAFailedDeployWithTheWrongUrl_KeepsFilesOnlyTheRemoteHas()
        {
            SeedRemote();
            WriteSiteFile("index.html", "home");
            var typo = Path.Combine(_root, "does-not-exist.git");
            Assert.False((await NewDeployer("main", typo).DeployWholeSite(_site)).WasSuccessful);

            var result = await NewDeployer("main").DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            var files = RemoteFiles("main");
            Assert.Equal("home", files["index.html"]);
            Assert.Contains("README.md", files.Keys);
        }

        [Fact]
        public async Task ChangedRemoteUrl_KeepsFilesOnlyTheNewRemoteHas()
        {
            SeedRemote();
            var moved = CreateRemote("moved", "LICENSE");
            WriteSiteFile("index.html", "home");
            Assert.True((await NewDeployer("main").DeployWholeSite(_site)).WasSuccessful);

            var result = await NewDeployer("main", moved).DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            using var bare = new Repository(moved);
            var tip = bare.Branches["main"].Tip;
            Assert.NotNull(tip["index.html"]);
            Assert.NotNull(tip["LICENSE"]);
        }

        [Fact]
        public async Task ChangedRemoteUrl_NewBranchStartsFromTheNewRemote()
        {
            SeedRemote();
            var moved = CreateRemote("moved", "LICENSE");
            WriteSiteFile("index.html", "home");
            Assert.True((await NewDeployer("gh-pages").DeployWholeSite(_site)).WasSuccessful);
            var oldTip = RemoteTipSha("gh-pages");

            var result = await NewDeployer("gh-pages", moved).DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            using var bare = new Repository(moved);
            var commits = bare.Branches["gh-pages"].Commits.Select(c => c.Sha).ToList();
            Assert.Contains(bare.Branches["main"].Tip.Sha, commits);
            Assert.DoesNotContain(oldTip, commits);
        }

        [Fact]
        public async Task RemoteBranchReplacedByOneNestedUnderItsName_StillDeploys()
        {
            // Git can't store refs for both "pages" and "pages/live", so the stale one has to be pruned.
            SeedRemote();
            WriteSiteFile("index.html", "v1");
            Assert.True((await NewDeployer("pages").DeployWholeSite(_site)).WasSuccessful);
            using (var bare = new Repository(_remote))
            {
                bare.Refs.Remove("refs/heads/pages");
                bare.Refs.Add("refs/heads/pages/live", bare.Branches["main"].Tip.Id);
            }

            WriteSiteFile("index.html", "v2");
            var result = await NewDeployer("main").DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            Assert.Equal("v2", RemoteFiles("main")["index.html"]);
        }

        [Fact]
        public async Task FirstDeploy_RemoteFileNameWithPatternCharacters_DoesNotOverwriteGeneratedFiles()
        {
            // As a pattern, "[ab].html" matches the generated a.html.
            var remote = CreateRemote("patterns", "[ab].html", "a.html");
            WriteSiteFile("a.html", "generated");

            var result = await NewDeployer("main", remote).DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            Assert.Equal("generated", File.ReadAllText(Path.Combine(_site, "a.html")));
            Assert.True(File.Exists(Path.Combine(_site, "[ab].html")), "the file only the remote has is kept");
        }

        [Fact]
        public async Task RemoteBranchReplacedByOneItWasNestedUnder_StillDeploys()
        {
            SeedRemote();
            WriteSiteFile("index.html", "v1");
            Assert.True((await NewDeployer("pages/live").DeployWholeSite(_site)).WasSuccessful);
            using (var bare = new Repository(_remote))
            {
                bare.Refs.Remove("refs/heads/pages/live");
                bare.Refs.Add("refs/heads/pages", bare.Branches["main"].Tip.Id);
            }

            WriteSiteFile("index.html", "v2");
            var result = await NewDeployer("main").DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            Assert.Equal("v2", RemoteFiles("main")["index.html"]);
        }

        [Fact]
        public async Task FirstDeploy_GeneratedFolderWithTheNameOfARemoteFile_Wins()
        {
            var remote = CreateRemote("clash", "about", "LICENSE");
            WriteSiteFile("about/index.html", "generated");

            var result = await NewDeployer("main", remote).DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            Assert.Equal("generated", File.ReadAllText(Path.Combine(_site, "about", "index.html")));
            using var bare = new Repository(remote);
            Assert.NotNull(bare.Branches["main"].Tip["about/index.html"]);
            Assert.NotNull(bare.Branches["main"].Tip["LICENSE"]);
        }

        [Fact]
        public async Task EmptyRemote_DeletedPageIsRemovedByTheSecondDeploy()
        {
            WriteSiteFile("index.html", "home");
            WriteSiteFile("old.html", "old");
            Assert.True((await NewDeployer("main").DeployWholeSite(_site)).WasSuccessful);
            File.Delete(Path.Combine(_site, "old.html"));

            var result = await NewDeployer("main").DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            Assert.Equal(new[] { "index.html" }, RemoteFiles("main").Keys);
        }

        [Fact]
        public async Task NothingChanged_AddsNoCommit()
        {
            SeedRemote();
            WriteSiteFile("index.html", "home");
            Assert.True((await NewDeployer("main").DeployWholeSite(_site)).WasSuccessful);
            var tip = RemoteTipSha("main");

            var result = await NewDeployer("main").DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            Assert.Equal(tip, RemoteTipSha("main"));
        }

        [Fact]
        public async Task FirstDeploy_GeneratedFileWithTheNameOfARemoteFolder_Wins()
        {
            var remote = CreateRemote("clash", "about/old.html", "LICENSE");
            WriteSiteFile("about", "generated");

            var result = await NewDeployer("main", remote).DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            using var bare = new Repository(remote);
            var tip = bare.Branches["main"].Tip;
            Assert.Equal("generated", ((Blob)tip["about"].Target).GetContentText());
            Assert.NotNull(tip["LICENSE"]);
        }

        [Fact]
        public async Task FirstDeploy_RemoteFileUnderALocalLink_IsNotWrittenThroughIt()
        {
            var remote = CreateRemote("linked", "assets/from-remote.txt");
            WriteSiteFile("index.html", "home");
            var outside = Path.Combine(_root, "outside");
            Directory.CreateDirectory(outside);
            LinkFolder(Path.Combine(_site, "assets"), outside);

            await NewDeployer("main", remote).DeployWholeSite(_site);

            Assert.Empty(Directory.GetFileSystemEntries(outside));
        }

        /// <summary>Links a folder to another. On Windows it's a junction, which needs no special permission.</summary>
        private static void LinkFolder(string link, string target)
        {
            if (!OperatingSystem.IsWindows())
            {
                Directory.CreateSymbolicLink(link, target);
                return;
            }

            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd", $"/c mklink /J \"{link}\" \"{target}\"")
            {
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            })!;
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }

        [Theory]
        [InlineData("..")]
        [InlineData(".git")]
        [InlineData(".GIT")]
        [InlineData(".git. ")]
        [InlineData("git~1")]
        public async Task FirstDeploy_RemoteFolderWithAnUnsafeName_IsRefused(string name)
        {
            var remote = CreateRemote("unsafe", "README.md");
            AddRawFolder(remote, name, "planted.txt");
            WriteSiteFile("index.html", "home");

            var result = await NewDeployer("main", remote).DeployWholeSite(_site);

            Assert.False(result.WasSuccessful);
            Assert.Empty(Directory.GetFiles(_root, "planted.txt", SearchOption.AllDirectories));
            Assert.Equal("home", File.ReadAllText(Path.Combine(_site, "index.html")));
        }

        /// <summary>
        /// Commits a folder holding one file to main. The tree is written byte by byte, because Git's own commands refuse
        /// these names.
        /// </summary>
        private static void AddRawFolder(string remote, string folder, string file)
        {
            using var bare = new Repository(remote);
            var blob = bare.ObjectDatabase.CreateBlob(new MemoryStream("planted"u8.ToArray()));
            var inner = WriteTree("100644", file, blob.Id);
            var root = WriteTree("40000", folder, inner);
            var sig = new Signature("someone", "someone@example.com", DateTimeOffset.Now);
            var parent = bare.Branches["main"].Tip;
            var commit = bare.ObjectDatabase.CreateCommit(sig, sig, "Add " + folder, bare.Lookup<Tree>(root), new[] { parent }, false);
            bare.Refs.UpdateTarget("refs/heads/main", commit.Sha);

            ObjectId WriteTree(string mode, string name, ObjectId id)
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes($"{mode} {name}\0").Concat(id.RawId).ToArray();
                return bare.ObjectDatabase.Write<Tree>(new MemoryStream(bytes), bytes.Length);
            }
        }

        [Fact]
        public async Task NewBranch_StartsFromTheRemotesDefaultBranch_WhateverItIsCalled()
        {
            var remote = CreateRemote("trunk", "LICENSE");
            string trunk;
            using (var bare = new Repository(remote))
            {
                // "archive" sorts before the default branch, and has an older history.
                bare.Refs.Add("refs/heads/archive", bare.Branches["main"].Tip.Id);
                var sig = new Signature("someone", "someone@example.com", DateTimeOffset.Now);
                var tip = bare.Branches["main"].Tip;
                trunk = bare.ObjectDatabase.CreateCommit(sig, sig, "Newer", tip.Tree, new[] { tip }, false).Sha;
                bare.Refs.Add("refs/heads/trunk", trunk);
                bare.Refs.UpdateTarget("HEAD", "refs/heads/trunk");
                bare.Refs.Remove("refs/heads/main");
            }

            WriteSiteFile("index.html", "home");
            var result = await NewDeployer("gh-pages", remote).DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            using var after = new Repository(remote);
            Assert.Equal(trunk, after.Branches["gh-pages"].Tip.Parents.Single().Sha);
        }

        [Fact]
        public async Task FileNamesWithSpacesAndAccents_ArePublishedAndRemoved()
        {
            SeedRemote();
            WriteSiteFile("caf\u00e9 menu/\u65e5\u672c.html", "page");
            Assert.True((await NewDeployer("main").DeployWholeSite(_site)).WasSuccessful);
            Assert.Equal("page", RemoteFiles("main")["caf\u00e9 menu/\u65e5\u672c.html"]);

            File.Delete(Path.Combine(_site, "caf\u00e9 menu", "\u65e5\u672c.html"));
            WriteSiteFile("index.html", "home");
            Assert.True((await NewDeployer("main").DeployWholeSite(_site)).WasSuccessful);

            Assert.DoesNotContain("caf\u00e9 menu/\u65e5\u672c.html", RemoteFiles("main").Keys);
        }

        [Fact]
        public async Task FirstDeploy_WhenARemoteFileCannotBeWritten_FailsWithoutDeletingTheOthers()
        {
            // No file system takes a 300 character name. "zz.md" comes after it, so it isn't restored before the failure.
            var remote = CreateRemote("toolong", "README.md");
            string before;
            using (var bare = new Repository(remote))
            {
                var blob = bare.ObjectDatabase.CreateBlob(new MemoryStream("kept"u8.ToArray()));
                var definition = new TreeDefinition()
                    .Add(new string('a', 300), blob, Mode.NonExecutableFile)
                    .Add("zz.md", blob, Mode.NonExecutableFile);
                var sig = new Signature("someone", "someone@example.com", DateTimeOffset.Now);
                before = bare.ObjectDatabase.CreateCommit(sig, sig, "Long name", bare.ObjectDatabase.CreateTree(definition), new[] { bare.Branches["main"].Tip }, false).Sha;
                bare.Refs.UpdateTarget("refs/heads/main", before);
            }

            WriteSiteFile("index.html", "home");
            var deployer = NewDeployer("main", remote);
            var result = await deployer.DeployWholeSite(_site);

            Assert.False(result.WasSuccessful);
            Assert.Equal(2, deployer.Pauses.Count);
            using var after = new Repository(remote);
            Assert.Equal(before, after.Branches["main"].Tip.Sha);
        }

        [Theory]
        [InlineData("index")]
        [InlineData("packed-refs")]
        [InlineData("tree")]
        [InlineData("subtree")]
        [InlineData("missing commit")]
        [InlineData("index.lock")]
        public async Task DamagedRepository_IsRepairedAndTheSiteDeployed(string damage)
        {
            SeedRemote();
            WriteSiteFile("index.html", "v1");
            WriteSiteFile("about/index.html", "about");
            Assert.True((await NewDeployer("main").DeployWholeSite(_site)).WasSuccessful);
            var before = RemoteTipSha("main");
            var git = Path.Combine(_site, ".git");
            var path = Path.Combine(git, damage);
            if (damage is "tree" or "subtree" or "missing commit")
            {
                using var repo = new Repository(_site);
                var tip = repo.Head.Tip;
                var sha = damage == "tree" ? tip.Tree.Sha : damage == "subtree" ? tip["about"].Target.Sha : tip.Sha;
                path = Path.Combine(git, "objects", sha[..2], sha[2..]);
                File.SetAttributes(path, FileAttributes.Normal);
            }

            if (damage == "missing commit")
            {
                File.Delete(path);
            }
            else
            {
                File.WriteAllText(path, "damaged");
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-1));
            }

            WriteSiteFile("index.html", "v2");
            var result = await NewDeployer("main").DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            Assert.Equal("v2", RemoteFiles("main")["index.html"]);
            Assert.Equal(before, RemoteParentSha("main"));
        }

        [Fact]
        public async Task RecentLock_IsLeftForTheProcessThatHoldsIt()
        {
            SeedRemote();
            WriteSiteFile("index.html", "v1");
            Assert.True((await NewDeployer("main").DeployWholeSite(_site)).WasSuccessful);
            var lockFile = Path.Combine(_site, ".git", "index.lock");
            File.WriteAllText(lockFile, "");

            WriteSiteFile("index.html", "v2");
            var result = await NewDeployer("main").DeployWholeSite(_site);

            Assert.False(result.WasSuccessful);
            Assert.True(File.Exists(lockFile));
            Assert.Equal("v1", RemoteFiles("main")["index.html"]);
        }

        [Theory]
        [InlineData("main")]
        [InlineData("gh-pages")]
        public async Task ChangedRemoteUrl_ToAnEmptyRepository_DoesNotPushTheOldHistory(string branch)
        {
            SeedRemote();
            WriteSiteFile("index.html", "home");
            Assert.True((await NewDeployer("main").DeployWholeSite(_site)).WasSuccessful);
            var oldTip = RemoteTipSha("main");
            File.Delete(Path.Combine(_site, "README.md"));
            var empty = Path.Combine(_root, "empty.git");
            Repository.Init(empty, isBare: true);

            var result = await NewDeployer(branch, empty).DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            using var bare = new Repository(empty);
            Assert.NotNull(bare.Branches[branch].Tip["index.html"]);
            Assert.DoesNotContain(oldTip, bare.Branches[branch].Commits.Select(c => c.Sha));
            Assert.All(bare.Branches[branch].Commits, c => Assert.Null(c["README.md"]));
        }

        [Theory]
        [InlineData("pages", "pages/live")]
        [InlineData("pages/live", "pages")]
        [InlineData("Pages", "pages/live")]
        public async Task ChangedBranch_ToOneNestedUnderTheOldName_OrTheReverse_Deploys(string before, string after)
        {
            SeedRemote();
            WriteSiteFile("index.html", "v1");
            Assert.True((await NewDeployer(before).DeployWholeSite(_site)).WasSuccessful);
            using (var bare = new Repository(_remote))
            {
                // The remote can't hold both either.
                bare.Refs.Remove("refs/heads/" + before);
            }

            WriteSiteFile("index.html", "v2");
            var result = await NewDeployer(after).DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            Assert.Equal("v2", RemoteFiles(after)["index.html"]);
        }

        [Fact]
        public async Task FirstDeploy_KeepsASubmodule()
        {
            SeedRemote();
            using (var bare = new Repository(_remote))
            {
                var tip = bare.Branches["main"].Tip;
                var definition = TreeDefinition.From(tip).AddGitLink("libs/theme", tip.Id);
                var sig = new Signature("someone", "someone@example.com", DateTimeOffset.Now);
                var commit = bare.ObjectDatabase.CreateCommit(sig, sig, "Add submodule", bare.ObjectDatabase.CreateTree(definition), new[] { tip }, false);
                bare.Refs.UpdateTarget("refs/heads/main", commit.Sha);
            }

            WriteSiteFile("index.html", "home");
            var result = await NewDeployer("main").DeployWholeSite(_site);

            Assert.True(result.WasSuccessful, result.Exception?.ToString() ?? result.Message);
            using var after = new Repository(_remote);
            Assert.NotNull(after.Branches["main"].Tip["index.html"]);
            Assert.Equal(Mode.GitLink, after.Branches["main"].Tip["libs/theme"]?.Mode);
        }

        private sealed class LeakyDeployer(Dictionary<string, string> parameters) : GitDeployer(parameters)
        {
            public override void SyncWithRemote(string folderPath, string branch) =>
                throw new InvalidOperationException("failed for https://me:secret-token@example.com/site.git");
        }

        [Fact]
        public async Task FailedDeploy_HidesTheTokenInTheError()
        {
            var result = await new LeakyDeployer(new Dictionary<string, string>
            {
                [GitDeployerDefinition.FieldNames.RemoteUrl] = "https://example.com/site.git",
                [GitDeployerDefinition.FieldNames.Email] = "xstatic@example.com",
                [GitDeployerDefinition.FieldNames.Username] = "me",
                [GitDeployerDefinition.FieldNames.Password] = "secret-token",
                [GitDeployerDefinition.FieldNames.Branch] = "main",
            }).DeployWholeSite(_site);

            Assert.False(result.WasSuccessful);
            Assert.DoesNotContain("secret-token", result.Exception!.ToString());
        }

        /// <summary>Creates another bare remote whose main branch has one commit containing the given files.</summary>
        private string CreateRemote(string name, params string[] files)
        {
            var remote = Path.Combine(_root, name + ".git");
            var seed = Path.Combine(_root, name + "-seed");
            Repository.Init(remote, isBare: true);
            Repository.Init(seed);
            using var repo = new Repository(seed);
            foreach (var file in files)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(seed, file))!);
                File.WriteAllText(Path.Combine(seed, file), "from " + name);
            }

            Commands.Stage(repo, "*");
            var sig = new Signature("seed", "seed@example.com", DateTimeOffset.Now);
            repo.Commit("Seed " + name, sig, sig);
            repo.Network.Remotes.Add("origin", remote);
            repo.Network.Push(repo.Network.Remotes["origin"], repo.Head.CanonicalName + ":refs/heads/main");
            using var bare = new Repository(remote);
            bare.Refs.UpdateTarget("HEAD", "refs/heads/main");
            return remote;
        }

        private string RemoteTipSha(string branch)
        {
            using var bare = new Repository(_remote);
            return bare.Branches[branch].Tip.Sha;
        }

        private string RemoteParentSha(string branch)
        {
            using var bare = new Repository(_remote);
            return bare.Branches[branch].Tip.Parents.Single().Sha;
        }

        private static string HeadSha(string folder)
        {
            using var repo = new Repository(folder);
            return repo.Head.Tip.Sha;
        }
    }
}
