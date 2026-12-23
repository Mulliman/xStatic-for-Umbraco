using LibGit2Sharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using XStatic.Core;
using XStatic.Core.Deploy;
using XStatic.Core.Helpers;

namespace XStatic.Git
{
    public class GitDeployer : IDeployer
    {
        public const string DeployerKey = "git";
        private readonly string _remoteUrl;
        private readonly string _email;
        private readonly string _username;
        private readonly string _password;
        private readonly string _branch;

        public GitDeployer(Dictionary<string, string> parameters)
        {
            _remoteUrl = parameters[GitDeployerDefinition.FieldNames.RemoteUrl];
            _email = parameters[GitDeployerDefinition.FieldNames.Email];
            _username = parameters[GitDeployerDefinition.FieldNames.Username];
            _password = parameters[GitDeployerDefinition.FieldNames.Password];
            _branch = parameters[GitDeployerDefinition.FieldNames.Branch];
        }

        public Task<XStaticResult> DeployWholeSite(string folderPath)
        {
            return TaskHelper.FromResultOf(() =>
            {
                var result = Deploy(folderPath);

                return result;
            });
        }

        public XStaticResult Deploy(string folderPath)
        {
            try
            {
                SyncWithRemote(folderPath, _branch);
                CommitAndPush(folderPath, _branch);
            }
            catch (Exception e)
            {
                return XStaticResult.Error("Error deploying site using Git.", RedactCredentials(e));
            }

            return XStaticResult.Success("Git branch committed and pushed to remote.");
        }

        /// <summary>
        /// The pauses before each retry of <see cref="SyncWithRemote"/>. One more attempt is made than there are delays.
        /// </summary>
        protected virtual IReadOnlyList<TimeSpan> SyncRetryDelays { get; } = new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5) };

        /// <summary>Waits between sync attempts. Tests override it so they don't sleep.</summary>
        protected virtual void Pause(TimeSpan delay) => Thread.Sleep(delay);

        /// <summary>
        /// Makes the output folder a repository whose <paramref name="branch"/> points at the remote's, without changing
        /// any of the generated files, so the next commit records exactly the difference between the remote and the
        /// generated site (deletions included) and its push is a fast forward.
        /// </summary>
        /// <remarks>
        /// The output folder's repository can be behind the remote (another server, deployment slot or person pushed to
        /// the branch) or damaged (an interrupted write, or a file system that returns a file before it is complete).
        /// A failed attempt is retried after a pause. Before the last attempt, a repository that can no longer be read
        /// is moved out of the output folder and a new one is started, which is safe because the files are never
        /// touched.
        /// </remarks>
        public virtual void SyncWithRemote(string folderPath, string branch)
        {
            var delays = SyncRetryDelays ?? Array.Empty<TimeSpan>();
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    if (attempt > 0 && attempt == delays.Count && !IsRepositoryReadable(folderPath))
                    {
                        MoveBrokenRepositoryAside(folderPath);
                    }

                    SyncOnce(folderPath, branch);
                    return;
                }
                catch (Exception e) when (attempt < delays.Count && (e is LibGit2SharpException || e is IOException || e is UnauthorizedAccessException))
                {
                    Pause(delays[attempt]);
                }
            }
        }

        private void SyncOnce(string folderPath, string branch)
        {
            Directory.CreateDirectory(folderPath);
            var isNew = !Repository.IsValid(folderPath);
            if (isNew)
            {
                Repository.Init(folderPath);
            }

            using var repo = new Repository(folderPath);

            // The Remote URL can be changed in the backoffice; follow it.
            var remote = repo.Network.Remotes["origin"];
            if (remote == null)
            {
                remote = repo.Network.Remotes.Add("origin", _remoteUrl);
            }
            else if (!string.Equals(remote.Url, _remoteUrl, StringComparison.Ordinal))
            {
                repo.Network.Remotes.Update("origin", r => r.Url = _remoteUrl);
                remote = repo.Network.Remotes["origin"];
            }

            var fetchOptions = new FetchOptions { CredentialsProvider = Credentials };
            Commands.Fetch(repo, "origin", new[] { "+refs/heads/*:refs/remotes/origin/*" }, fetchOptions, null);

            // Commits are always made on the configured branch.
            var localRef = "refs/heads/" + branch;
            repo.Refs.UpdateTarget("HEAD", localRef);

            var target = repo.Branches["origin/" + branch]?.Tip;
            if (target == null)
            {
                // A branch the remote doesn't have yet starts from the remote's default branch, as it did when the
                // repository was cloned. An empty remote has neither: the first commit then starts the branch.
                target = RemoteDefaultBranchTip(repo, remote);
                if (target == null)
                {
                    return;
                }
            }

            if (repo.Branches[branch] == null)
            {
                repo.CreateBranch(branch, target);
            }

            repo.Reset(ResetMode.Mixed, target);
            if (isNew)
            {
                // A new repository behaves as the clone it replaces did: files on the remote that the generated site
                // doesn't have (a README, say) stay. After that, the output folder decides, as it always has.
                CheckOutMissingFiles(repo, folderPath, target, target.Tree.Select(e => e.Path).ToList());
            }
            else
            {
                CheckOutMissingFiles(repo, folderPath, target, FileHelpers.DefaultNonDeletePaths.Where(p => p != ".git").ToList());
            }
        }

        private Commit RemoteDefaultBranchTip(Repository repo, Remote remote)
        {
            var head = repo.Network.ListReferences(remote, Credentials)
                .OfType<SymbolicReference>()
                .FirstOrDefault(r => r.CanonicalName == "HEAD");
            var name = head?.TargetIdentifier;
            if (name == null || !name.StartsWith("refs/heads/", StringComparison.Ordinal))
            {
                return repo.Branches.FirstOrDefault(b => b.IsRemote)?.Tip;
            }

            return repo.Branches["origin/" + name.Substring("refs/heads/".Length)]?.Tip;
        }

        /// <summary>
        /// Writes each of <paramref name="paths"/> (files or folders in <paramref name="commit"/>) that isn't in the
        /// output folder, never overwriting a generated file. With an existing repository this is only the paths Clean
        /// keeps, such as <c>CNAME</c>, which hosts add to the branch (GitHub Pages writes it when a custom domain is
        /// set): one on the remote but missing locally is restored so the next commit doesn't delete it.
        /// </summary>
        private static void CheckOutMissingFiles(Repository repo, string folderPath, Commit commit, IList<string> paths)
        {
            var missing = new List<string>();
            foreach (var path in paths)
            {
                var entry = commit[path];
                if (entry == null)
                {
                    continue;
                }

                missing.AddRange(Files(entry).Where(f => !File.Exists(Path.Combine(folderPath, f))));
            }

            if (missing.Count > 0)
            {
                repo.CheckoutPaths(commit.Sha, missing, new CheckoutOptions { CheckoutModifiers = CheckoutModifiers.Force });
            }

            static IEnumerable<string> Files(TreeEntry entry) => entry.TargetType == TreeEntryTargetType.Tree
                ? ((Tree)entry.Target).SelectMany(Files)
                : entry.TargetType == TreeEntryTargetType.Blob ? new[] { entry.Path } : Array.Empty<string>();
        }

        /// <summary>True when there is no repository yet, or the one there can be opened and every ref read.</summary>
        private static bool IsRepositoryReadable(string folderPath)
        {
            if (!Directory.Exists(Path.Combine(folderPath, ".git")))
            {
                return true;
            }

            try
            {
                if (!Repository.IsValid(folderPath))
                {
                    return false;
                }

                // Listing refs skips one that can't be parsed, so read the loose ref files themselves: each must hold
                // an object id or a symbolic ref.
                var refsFolder = Path.Combine(folderPath, ".git", "refs");
                if (Directory.Exists(refsFolder))
                {
                    foreach (var file in Directory.EnumerateFiles(refsFolder, "*", SearchOption.AllDirectories))
                    {
                        var text = File.ReadAllText(file).Trim();
                        var isId = (text.Length == 40 || text.Length == 64) && text.All(Uri.IsHexDigit);
                        if (!isId && !text.StartsWith("ref: ", StringComparison.Ordinal))
                        {
                            return false;
                        }
                    }
                }

                using var repo = new Repository(folderPath);
                _ = repo.Head?.Tip;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Moves <c>.git</c> to a folder beside the output folder (a move works on Git's read-only object files, and
        /// outside the output folder it is never committed), then tries to delete it.
        /// </summary>
        private static void MoveBrokenRepositoryAside(string folderPath)
        {
            var git = Path.Combine(folderPath, ".git");
            var aside = folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + "_broken-git-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
            Directory.Move(git, aside);

            try
            {
                foreach (var file in Directory.EnumerateFiles(aside, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(aside, true);
            }
            catch (Exception)
            {
                // Left for someone to delete; it no longer affects deploys.
            }
        }

        private Credentials Credentials(string url, string usernameFromUrl, SupportedCredentialTypes types) =>
            new UsernamePasswordCredentials { Username = _username, Password = _password };

        /// <summary>
        /// Git errors can quote the remote URL, which may hold a username and token (https://user:token@host/...).
        /// The error is shown in the backoffice and written to the log, so when it contains the password or the
        /// URL's credentials, a copy with them replaced by *** is returned instead.
        /// </summary>
        protected virtual Exception RedactCredentials(Exception exception)
        {
            var secrets = new List<string>();

            if (!string.IsNullOrEmpty(_password) && _password.Length >= 3)
            {
                // Shorter passwords aren't replaced: "***" in place of every "ab" would wreck the message.
                secrets.Add(_password);
                secrets.Add(Uri.EscapeDataString(_password));
            }

            if (Uri.TryCreate(_remoteUrl, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.UserInfo))
            {
                secrets.Add(uri.UserInfo);
                secrets.Add(Uri.UnescapeDataString(uri.UserInfo));
            }

            if (secrets.Count == 0)
            {
                return exception;
            }

            var messages = new List<string>();
            for (var current = exception; current != null; current = current.InnerException)
            {
                messages.Add(current.Message ?? string.Empty);
            }

            if (!messages.Any(m => secrets.Any(s => m.Contains(s, StringComparison.Ordinal))))
            {
                return exception;
            }

            var redacted = string.Join(" ", messages.Select(m =>
            {
                foreach (var secret in secrets.OrderByDescending(s => s.Length))
                {
                    m = m.Replace(secret, "***", StringComparison.Ordinal);
                }

                return m;
            }));

            return new XStaticException($"{exception.GetType().Name}: {redacted}");
        }

        public void CloneRepo(string folderPath, string branch)
        {
            var tempdir = folderPath + "_temp";

            if (Directory.Exists(tempdir))
            {
                Directory.Delete(tempdir, true);
            }

            // The generated site is moved aside so the remote can be cloned into the output folder,
            // then copied back on top of the clone.
            Directory.Move(folderPath, tempdir);

            try
            {
                var cloneOptions = new CloneOptions();
                cloneOptions.FetchOptions.CredentialsProvider = (_url, _user, _cred) => new UsernamePasswordCredentials
                {
                    Username = _username,
                    Password = _password,
                };

                Repository.Clone(_remoteUrl, folderPath, cloneOptions);
            }
            catch
            {
                // The clone failed (wrong URL, credentials or network). Put the generated site back, so it isn't
                // lost and the next attempt doesn't delete it along with the temp folder.
                if (Directory.Exists(folderPath))
                {
                    Directory.Delete(folderPath, true);
                }

                Directory.Move(tempdir, folderPath);
                throw;
            }

            FileHelpers.CopyFilesInFolder(tempdir, folderPath);
            Directory.Delete(tempdir, true);
        }

        public void CommitAndPush(string folderPath, string branch)
        {
            using var repo = new Repository(folderPath);

            if (!repo.Branches.Any())
            {
                var initSig = GetSignature();
                repo.Commit($"xStatic init", initSig, initSig);
            }

            if (repo.Branches?.FirstOrDefault(b => b.FriendlyName == branch) == null)
            {
                repo.CreateBranch(branch);
            }

            var gitBranch = Commands.Checkout(repo, branch);

            Commands.Stage(repo, "*");

            if (repo.RetrieveStatus().IsDirty)
            {
                var sig = GetSignature();

                repo.Commit($"xStatic build {DateTime.Now.ToString("yyyy-MM-dd HH:mm")}", sig, sig);
            }

            Remote remote = repo.Network.Remotes["origin"];
            var options = new PushOptions();
            options.CredentialsProvider = (_url, _user, _cred) => new UsernamePasswordCredentials { Username = _username, Password = _password };
            repo.Network.Push(remote, gitBranch.CanonicalName, options);
        }

        private Signature GetSignature()
        {
            return new Signature(_username, _email, DateTimeOffset.Now);
        }
    }
}