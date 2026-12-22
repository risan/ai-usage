using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace AiUsage
{
    // Finds and installs releases from GitHub. The native host reads the saved version and restarts after an install.
    internal static class Updates
    {
        // native/main.c explains these exit codes.
        internal const int Failed = 1, NotWritable = 3, AlreadyCurrent = 4;

        private const string LatestRelease = "https://api.github.com/repos/risan/ai-usage/releases/latest";
        private const string DownloadRoot = "https://github.com/risan/ai-usage/releases/download/";
        private const string AssetName = "AiUsage.exe";
        private const string StateFile = "update.txt";
        private const int MaxMetadata = 1024 * 1024;
        private const int MaxDownload = 32 * 1024 * 1024;
        private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);

        private sealed class Release
        {
            public Version Version;
            public string Url, Sha256;
        }

        private static string DataDirectory
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AiUsage");
            }
        }

        // Null when the managed worker runs without its versioned host.
        internal static Version InstalledVersion()
        {
            try
            {
                Version version = FileVersion(Connections.HostExecutablePath());
                return version.Major == 0 && version.Minor == 0 && version.Build == 0 ? null : version;
            }
            catch (Exception) { return null; }
        }

        // A failed automatic check stays silent and runs again with the next refresh.
        internal static Task CheckIfDue()
        {
            return Task.Run(() =>
            {
                try
                {
                    TimeSpan age = DateTime.UtcNow - File.GetLastWriteTimeUtc(Path.Combine(DataDirectory, StateFile));
                    if (age < TimeSpan.Zero || age >= CheckInterval)
                        Check(TimeSpan.FromSeconds(5));
                }
                catch (Exception) { }
            });
        }

        internal static int Check()
        {
            try
            {
                Check(TimeSpan.FromSeconds(20));
                return 0;
            }
            catch (Exception) { return Failed; }
        }

        internal static Version Check(TimeSpan timeout)
        {
            using (HttpClient client = CreateClient(timeout))
            {
                Version version = ReadLatest(client).Version;
                if (!AppState.WriteAtomically(DataDirectory, StateFile, path => File.WriteAllText(path, version.ToString(3))))
                    throw new IOException("The update check could not be saved.");
                return version;
            }
        }

        internal static int Install()
        {
            string staged = null;
            try
            {
                string host = Connections.HostExecutablePath();
                string id = Guid.NewGuid().ToString("N");
                using (HttpClient client = CreateClient(TimeSpan.FromMinutes(3)))
                {
                    Release release = ReadLatest(client);
                    if (release.Version <= FileVersion(host))
                        return AlreadyCurrent;

                    // Stage beside the host so the swap stays on one volume.
                    staged = host + ".update-" + id;
                    Download(client, release, staged);
                    if (FileVersionInfo.GetVersionInfo(staged).ProductName != "AiUsage" || FileVersion(staged) != release.Version)
                        throw new InvalidDataException("The download is not the expected AiUsage release.");
                }
                Swap(staged, host, host + ".old-" + id);
                return 0;
            }
            catch (UnauthorizedAccessException) { return NotWritable; }
            catch (Exception) { return Failed; }
            finally
            {
                if (staged != null)
                    TryDelete(staged);
            }
        }

        // Windows can rename a running executable but not delete it, so the next version removes it.
        internal static void CleanUp()
        {
            try
            {
                string host = Connections.HostExecutablePath();
                string name = Path.GetFileName(host);
                foreach (string path in Directory.GetFiles(Path.GetDirectoryName(host), name + ".*"))
                {
                    if (Regex.IsMatch(Path.GetFileName(path).Substring(name.Length), @"\A\.(?:old|update)-[0-9a-f]{32}\z"))
                        TryDelete(path);
                }
            }
            catch (Exception) { }
        }

        private static HttpClient CreateClient(TimeSpan timeout)
        {
            var client = new HttpClient(new HttpClientHandler
            {
                // The standalone Framework build can otherwise use legacy TLS defaults.
                SslProtocols = SslProtocols.Tls12,
                UseCookies = false
            })
            {
                Timeout = timeout,
                MaxResponseContentBufferSize = MaxMetadata
            };
            client.DefaultRequestHeaders.Add("User-Agent", "AiUsage"); // GitHub rejects requests without one.
            return client;
        }

        private static Release ReadLatest(HttpClient client)
        {
            string json = client.GetStringAsync(LatestRelease).GetAwaiter().GetResult();
            return ParseRelease(json);
        }

        private static Release ParseRelease(string json)
        {
            var root = new JavaScriptSerializer { MaxJsonLength = MaxMetadata }.DeserializeObject(json) as IDictionary<string, object>;
            Match tag = Regex.Match(Text(root, "tag_name"), @"\Av([0-9]{1,4}\.[0-9]{1,4}\.[0-9]{1,4})\z");
            object assets = null;
            if (!tag.Success || !root.TryGetValue("assets", out assets) || !(assets is IEnumerable))
                throw new InvalidDataException("GitHub returned an unexpected release.");

            foreach (object item in (IEnumerable)assets)
            {
                var asset = item as IDictionary<string, object>;
                if (Text(asset, "name") != AssetName)
                    continue;
                string url = Text(asset, "browser_download_url");
                Match digest = Regex.Match(Text(asset, "digest"), @"\Asha256:([0-9a-f]{64})\z");
                if (url != DownloadRoot + tag.Value + "/" + AssetName || !digest.Success)
                    break;
                return new Release { Version = new Version(tag.Groups[1].Value), Url = url, Sha256 = digest.Groups[1].Value };
            }
            throw new InvalidDataException("The release has no verifiable executable.");
        }

        private static string Text(IDictionary<string, object> fields, string key)
        {
            object value;
            return fields != null && fields.TryGetValue(key, out value) ? value as string ?? "" : "";
        }

        private static void Download(HttpClient client, Release release, string path)
        {
            using (var response = client.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
            using (var sha256 = SHA256.Create())
            {
                response.EnsureSuccessStatusCode();
                using (Stream source = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
                using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[64 * 1024];
                    int count;
                    while ((count = source.Read(buffer, 0, buffer.Length)) != 0)
                    {
                        if (file.Length + count > MaxDownload)
                            throw new InvalidDataException("The download is too large.");
                        file.Write(buffer, 0, count);
                        sha256.TransformBlock(buffer, 0, count, null, 0);
                    }
                    sha256.TransformFinalBlock(buffer, 0, 0);
                    file.Flush(true);
                }
                if (BitConverter.ToString(sha256.Hash).Replace("-", "").ToLowerInvariant() != release.Sha256)
                    throw new InvalidDataException("The download does not match its published SHA-256 digest.");
            }
        }

        // The path must keep working because status-line hooks run the host by its exact path.
        private static void Swap(string staged, string host, string backup)
        {
            try
            {
                File.Replace(staged, host, backup, true);
            }
            catch (Exception)
            {
                if (!File.Exists(host) && File.Exists(backup))
                    File.Move(backup, host);
                throw;
            }
        }

        private static Version FileVersion(string path)
        {
            FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
            return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
