using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace XStatic.Core.Tests.Deploy
{
    /// <summary>
    /// A real Git server on a free loopback port, serving bare repositories from a temp folder over HTTP with a username
    /// and token. Git's own server program (<c>git http-backend</c>) does the work, so it needs Git installed but no
    /// Docker.
    /// </summary>
    public sealed class GitTestServer : IAsyncDisposable
    {
        public const string Username = "xstest";
        public const string Password = "xstest-token";

        private readonly WebApplication _app;
        private int _failuresLeft;

        /// <summary>The folder holding the bare repositories.</summary>
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "xstatic-git-server-" + Guid.NewGuid().ToString("N"));

        /// <summary>How many requests signed in with the right username and token.</summary>
        public int AuthenticatedRequests;

        private GitTestServer()
        {
            Directory.CreateDirectory(Root);
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
            _app = builder.Build();
            _app.Run(HandleAsync);
        }

        public static async Task<GitTestServer> StartAsync()
        {
            var server = new GitTestServer();
            await server._app.StartAsync();
            return server;
        }

        public string UrlOf(string repository) => _app.Urls.Single() + "/" + repository;

        public string PathOf(string repository) => Path.Combine(Root, repository);

        /// <summary>Answers the next requests with 503 Service Unavailable.</summary>
        public void FailNextRequests(int count) => _failuresLeft = count;

        /// <summary>Makes a repository refuse every push to a branch, as a protected branch does.</summary>
        public void RefusePushes(string repository)
        {
            var hook = Path.Combine(PathOf(repository), "hooks", "pre-receive");
            Directory.CreateDirectory(Path.GetDirectoryName(hook)!);
            File.WriteAllText(hook, "#!/bin/sh\nexit 1\n");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        private async Task HandleAsync(HttpContext context)
        {
            if (Interlocked.Decrement(ref _failuresLeft) >= 0)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }

            var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Username}:{Password}"));
            if (context.Request.Headers.Authorization != expected)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers.WWWAuthenticate = "Basic realm=\"xStatic tests\"";
                return;
            }

            Interlocked.Increment(ref AuthenticatedRequests);
            await RunBackendAsync(context);
        }

        /// <summary>Runs <c>git http-backend</c> as a CGI program: the request goes in, headers and a body come out.</summary>
        private async Task RunBackendAsync(HttpContext context)
        {
            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body);

            var start = new ProcessStartInfo("git", "http-backend")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            start.Environment["GIT_PROJECT_ROOT"] = Root;
            start.Environment["GIT_HTTP_EXPORT_ALL"] = "1";
            start.Environment["REQUEST_METHOD"] = context.Request.Method;
            start.Environment["PATH_INFO"] = context.Request.Path.Value;
            start.Environment["QUERY_STRING"] = context.Request.QueryString.Value?.TrimStart('?') ?? "";
            start.Environment["CONTENT_TYPE"] = context.Request.ContentType ?? "";
            start.Environment["CONTENT_LENGTH"] = body.Length.ToString();
            start.Environment["HTTP_CONTENT_ENCODING"] = context.Request.Headers.ContentEncoding.ToString();
            // Being signed in is what lets http-backend accept pushes.
            start.Environment["REMOTE_USER"] = Username;
            start.Environment["REMOTE_ADDR"] = IPAddress.Loopback.ToString();

            using var process = Process.Start(start)!;
            var errors = process.StandardError.ReadToEndAsync();
            using var output = new MemoryStream();
            var reading = process.StandardOutput.BaseStream.CopyToAsync(output);
            try
            {
                body.Position = 0;
                await body.CopyToAsync(process.StandardInput.BaseStream);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // It answered without reading the whole request.
            }

            await Task.WhenAll(reading, errors);
            await process.WaitForExitAsync();

            var response = output.ToArray();
            var headersEnd = response.AsSpan().IndexOf("\r\n\r\n"u8);
            if (headersEnd < 0)
            {
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await context.Response.WriteAsync("git http-backend failed: " + await errors);
                return;
            }

            foreach (var line in Encoding.ASCII.GetString(response, 0, headersEnd).Split("\r\n"))
            {
                var parts = line.Split(':', 2, StringSplitOptions.TrimEntries);
                if (parts[0].Equals("Status", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = int.Parse(parts[1].Split(' ')[0]);
                }
                else
                {
                    context.Response.Headers[parts[0]] = parts[1];
                }
            }

            await context.Response.Body.WriteAsync(response.AsMemory(headersEnd + 4));
        }

        public async ValueTask DisposeAsync()
        {
            await _app.DisposeAsync();
            try
            {
                // Git marks object files read-only, which stops Directory.Delete.
                foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(Root, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // It's in the temp folder, so leave it.
            }
        }
    }

    /// <summary>A test that needs Git installed. Skipped without it, except in CI, where it must run.</summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class GitInstalledFactAttribute : FactAttribute
    {
        internal static readonly bool CanRun = Environment.GetEnvironmentVariable("CI") == "true" || GitIsInstalled();

        public GitInstalledFactAttribute()
        {
            if (!CanRun)
            {
                Skip = "Git isn't installed, or isn't on the PATH.";
            }
        }

        private static bool GitIsInstalled()
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo("git", "--version") { RedirectStandardOutput = true, CreateNoWindow = true });
                process!.WaitForExit();
                return process.ExitCode == 0;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return false;
            }
        }
    }

    /// <summary>A <see cref="GitInstalledFactAttribute"/> with parameters.</summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class GitInstalledTheoryAttribute : TheoryAttribute
    {
        public GitInstalledTheoryAttribute()
        {
            if (!GitInstalledFactAttribute.CanRun)
            {
                Skip = "Git isn't installed, or isn't on the PATH.";
            }
        }
    }
}
