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

        /// <summary>Set in the repository's own config until its first sync with the remote has finished.</summary>
        private const string FirstSyncPendingKey = "xstatic.firstsyncpending";
        private const string SymbolicLinksKey = "core.symlinks";
        private const string TrackingPrefix = "refs/remotes/origin/";
        private const string LocalPrefix = "refs/heads/";

        /// <summary>Git holds its lock files for moments, so one this old was left by a process that died.</summary>
        private static readonly TimeSpan StaleLockAge = TimeSpan.FromMinutes(1);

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
                    if (attempt > 0 && attempt == delays.Count)
                    {
                        DeleteStaleLocks(folderPath);
                        if (!IsRepositoryReadable(folderPath))
                        {
                            MoveBrokenRepositoryAside(folderPath);
                        }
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
            var isCreated = !Repository.IsValid(folderPath);
            if (isCreated)
            {
                Repository.Init(folderPath);
            }

            using var repo = new Repository(folderPath);
            if (isCreated)
            {
                repo.Config.Set(FirstSyncPendingKey, true, ConfigurationLevel.Local);
            }

            // The Remote URL can be changed in the backoffice; follow it.
            var remote = repo.Network.Remotes["origin"];
            if (remote == null)
            {
                repo.Config.Set(FirstSyncPendingKey, true, ConfigurationLevel.Local);
                remote = repo.Network.Remotes.Add("origin", _remoteUrl);
            }
            else if (!string.Equals(remote.Url, _remoteUrl, StringComparison.Ordinal))
            {
                if (!IsSameRepository(remote.Url, _remoteUrl))
                {
                    repo.Config.Set(FirstSyncPendingKey, true, ConfigurationLevel.Local);
                }

                repo.Network.Remotes.Update("origin", r => r.Url = _remoteUrl);
                remote = repo.Network.Remotes["origin"];
            }

            // Forget branches the remote no longer has. Fetch's own pruning runs after it writes the new refs, which is too
            // late when "pages" was replaced by "pages/live": Git can't store both.
            var remoteRefs = repo.Network.ListReferences(remote, Credentials).ToList();
            var remoteNames = remoteRefs.Select(r => r.CanonicalName).ToHashSet(StringComparer.Ordinal);
            foreach (var tracking in repo.Refs.Where(r => r.CanonicalName.StartsWith(TrackingPrefix, StringComparison.Ordinal)).ToList())
            {
                if (!remoteNames.Contains("refs/heads/" + tracking.CanonicalName.Substring(TrackingPrefix.Length)))
                {
                    repo.Refs.Remove(tracking);
                }
            }

            var fetchOptions = new FetchOptions { CredentialsProvider = Credentials };
            Commands.Fetch(repo, "origin", new[] { "+refs/heads/*:refs/remotes/origin/*" }, fetchOptions, null);

            // Commits are always made on the configured branch.
            var localRef = LocalPrefix + branch;
            repo.Refs.UpdateTarget("HEAD", localRef);

            // As above, Git can't store both "pages" and "pages/live", so forget a local branch left from an earlier setting.
            // Case is ignored because Windows' file system does.
            RemoveLocalBranches(repo, r => r.StartsWith(localRef + "/", StringComparison.OrdinalIgnoreCase)
                || localRef.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase));

            var target = repo.Branches["origin/" + branch]?.Tip;
            if (target == null)
            {
                // A branch the remote doesn't have yet starts from the remote's default branch, as it did when the
                // repository was cloned. An empty remote has neither: the first commit then starts the branch.
                target = RemoteDefaultBranchTip(repo, remoteRefs);
                if (target == null && remoteNames.Any(n => n.StartsWith(LocalPrefix, StringComparison.Ordinal)))
                {
                    // Not empty, so the commit is missing from the local repository. The last attempt replaces it.
                    throw new LibGit2SharpException("The latest commit on the remote can't be read from the local repository.");
                }

                if (target == null)
                {
                    // Anything here came from another remote, or from a push this one refused. Don't publish its history.
                    RemoveLocalBranches(repo, _ => true);
                    repo.Index.Clear();
                    repo.Index.Write();
                    repo.Config.Unset(FirstSyncPendingKey, ConfigurationLevel.Local);
                    return;
                }
            }

            if (repo.Branches[branch] == null)
            {
                repo.CreateBranch(branch, target);
            }

            repo.Reset(ResetMode.Mixed, target);
            if (repo.Config.Get<bool>(FirstSyncPendingKey, ConfigurationLevel.Local)?.Value == true)
            {
                // The first sync with a remote behaves as the clone it replaces did: files on the remote that the
                // generated site doesn't have (a README, say) stay. After that, the output folder decides, as it always
                // has. The setting is only cleared once they are written, so a failed attempt can't lead to the next one
                // deleting them from the remote.
                CheckOutMissingFiles(repo, folderPath, target, target.Tree.Select(e => e.Path).ToList());
                repo.Config.Unset(FirstSyncPendingKey, ConfigurationLevel.Local);
            }
            else
            {
                CheckOutMissingFiles(repo, folderPath, target, FileHelpers.DefaultNonDeletePaths.Where(p => p != ".git").ToList());
            }
        }

        private static void RemoveLocalBranches(Repository repo, Func<string, bool> matches)
        {
            var names = repo.Refs.Select(r => r.CanonicalName)
                .Where(n => n.StartsWith(LocalPrefix, StringComparison.Ordinal) && matches(n))
                .ToList();
            names.ForEach(n => repo.Refs.Remove(n));
        }

        /// <summary>
        /// True when two URLs differ at most in their credentials, so replacing a token held in the Remote URL isn't
        /// treated as a move to another repository.
        /// </summary>
        private static bool IsSameRepository(string first, string second)
        {
            return string.Equals(WithoutCredentials(first), WithoutCredentials(second), StringComparison.Ordinal);

            static string WithoutCredentials(string url) =>
                Uri.TryCreate(url, UriKind.Absolute, out var uri)
                    ? uri.GetComponents(UriComponents.AbsoluteUri & ~UriComponents.UserInfo, UriFormat.UriEscaped)
                    : url;
        }

        private static Commit RemoteDefaultBranchTip(Repository repo, IEnumerable<Reference> remoteRefs)
        {
            var head = remoteRefs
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
            // Written directly rather than with CheckoutPaths, which treats names as patterns: restoring "[ab].html" would
            // also overwrite a generated a.html.
            foreach (var path in paths)
            {
                var entry = commit[path];
                if (entry == null)
                {
                    continue;
                }

                foreach (var file in Files(entry))
                {
                    WriteIfMissing(repo, folderPath, file);
                }
            }

            static IEnumerable<TreeEntry> Files(TreeEntry entry) => entry.TargetType == TreeEntryTargetType.Tree
                ? ((Tree)entry.Target).SelectMany(Files)
                : new[] { entry };
        }

        private static void WriteIfMissing(Repository repo, string folderPath, TreeEntry file)
        {
            var segments = file.Path.Split('/');
            if (segments.Any(IsUnsafeName))
            {
                // Git refuses to check these out too.
                throw new XStaticException($"The remote has a file that can't be written to the output folder: {file.Path}");
            }

            // A generated file in place of one of the remote's folders wins, and nothing is written through a link.
            var parent = folderPath;
            foreach (var segment in segments.Take(segments.Length - 1))
            {
                parent = Path.Combine(parent, segment);
                if (File.Exists(parent) || new DirectoryInfo(parent).LinkTarget != null)
                {
                    return;
                }
            }

            // So does a generated folder in place of one of the remote's files.
            var destination = Path.Combine(parent, segments[^1]);
            if (File.Exists(destination) || Directory.Exists(destination) || new FileInfo(destination).LinkTarget != null)
            {
                return;
            }

            if (file.TargetType == TreeEntryTargetType.GitLink)
            {
                // A submodule. An empty folder is what a clone leaves, and is enough for the submodule to stay.
                Directory.CreateDirectory(destination);
                return;
            }

            Directory.CreateDirectory(parent);
            var blob = (Blob)file.Target;
            if (file.Mode == Mode.SymbolicLink && UsesSymbolicLinks(repo))
            {
                try
                {
                    File.CreateSymbolicLink(destination, blob.GetContentText());
                    return;
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    // Windows needs a permission to create links. Without it, do as Git does when links are turned off:
                    // keep the link as a text file holding its target, which is still committed as a link.
                    repo.Config.Set(SymbolicLinksKey, false, ConfigurationLevel.Local);
                }
            }

            try
            {
                using var content = blob.GetContentStream();
                using var output = new FileStream(destination, FileMode.CreateNew);
                content.CopyTo(output);
            }
            catch
            {
                // Half a file would look like a generated one to the next attempt, and be published.
                File.Delete(destination);
                throw;
            }

            if (file.Mode == Mode.ExecutableFile && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(destination, File.GetUnixFileMode(destination)
                    | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }
        }

        private static bool UsesSymbolicLinks(Repository repo) =>
            repo.Config.Get<bool>(SymbolicLinksKey)?.Value ?? !OperatingSystem.IsWindows();

        /// <summary>True for a name that could reach outside the output folder or into its repository.</summary>
        private static bool IsUnsafeName(string name)
        {
            // Windows ignores trailing dots and spaces, and GIT~1 is the short name of .git.
            var trimmed = name.TrimEnd('.', ' ');
            return trimmed.Length == 0
                || trimmed.Equals(".git", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("git~1", StringComparison.OrdinalIgnoreCase)
                || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0;
        }

        /// <summary>
        /// Deletes lock files left behind when a process died while deploying (an app restart, say). Until they are gone
        /// Git refuses to change the repository, which is otherwise fine.
        /// </summary>
        private static void DeleteStaleLocks(string folderPath)
        {
            try
            {
                var git = Path.Combine(folderPath, ".git");
                var refs = Path.Combine(git, "refs");
                var locks = Directory.EnumerateFiles(git, "*.lock")
                    .Concat(Directory.Exists(refs) ? Directory.EnumerateFiles(refs, "*.lock", SearchOption.AllDirectories) : Array.Empty<string>())
                    .Where(f => DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > StaleLockAge)
                    .ToList();
                locks.ForEach(DeleteUnlessInUse);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                // There is no repository.
            }

            static void DeleteUnlessInUse(string file)
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    // The sync reports it, if it matters.
                }
            }
        }

        /// <summary>
        /// True when there is no repository yet, or the one there can be opened and its index, every ref, and the
        /// commits and folders the branches point at can be read.
        /// </summary>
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
                        if (file.EndsWith(".lock", StringComparison.Ordinal))
                        {
                            continue;
                        }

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
                _ = repo.Index.Count;
                foreach (var branch in repo.Branches)
                {
                    if (branch.Tip == null)
                    {
                        return false; // its commit is missing
                    }

                    ReadFolders(branch.Tip.Tree);
                }

                return true;
            }
            catch (Exception)
            {
                return false;
            }

            static void ReadFolders(Tree tree)
            {
                foreach (var entry in tree.Where(e => e.TargetType == TreeEntryTargetType.Tree))
                {
                    ReadFolders((Tree)entry.Target);
                }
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

            // Stage throws for a file that replaces a link, or the reverse. Where Git's symlink setting is off it can't tell
            // them apart, and would publish the file's contents as a link. Untracked first, it is staged as a new file.
            var typeChanges = repo.RetrieveStatus().Where(e => e.State.HasFlag(FileStatus.TypeChangeInWorkdir)
                || (e.State.HasFlag(FileStatus.ModifiedInWorkdir)
                    && repo.Index[e.FilePath]?.Mode == Mode.SymbolicLink
                    && new FileInfo(Path.Combine(folderPath, e.FilePath)).LinkTarget == null)).ToList();
            if (typeChanges.Count > 0)
            {
                typeChanges.ForEach(e => repo.Index.Remove(e.FilePath));
                repo.Index.Write();
            }

            Commands.Stage(repo, "*");

            if (repo.RetrieveStatus().IsDirty)
            {
                var sig = GetSignature();

                repo.Commit($"xStatic build {DateTime.Now.ToString("yyyy-MM-dd HH:mm")}", sig, sig);
            }

            Remote remote = repo.Network.Remotes["origin"];
            var options = new PushOptions();
            options.CredentialsProvider = (_url, _user, _cred) => new UsernamePasswordCredentials { Username = _username, Password = _password };

            // A server can accept the push but refuse the branch (a protected branch, say). That isn't thrown.
            var refusals = new List<string>();
            options.OnPushStatusError = e => refusals.Add($"{e.Reference}: {e.Message}");
            repo.Network.Push(remote, gitBranch.CanonicalName, options);

            if (refusals.Count > 0)
            {
                throw new XStaticException("The remote refused the push. " + string.Join("; ", refusals));
            }
        }

        private Signature GetSignature()
        {
            return new Signature(_username, _email, DateTimeOffset.Now);
        }
    }
}