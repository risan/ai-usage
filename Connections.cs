using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace AiUsage
{
    internal static class Connections
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private const int MaxKeyCharacters = 1024;

        internal static string HostExecutablePath()
        {
            string host = Environment.GetEnvironmentVariable("AIUSAGE_HOST_PATH");
            if (host == null) return Application.ExecutablePath;
            string path = LocalDrivePath(host);
            if (!string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                throw new IOException("The AiUsage host executable is unavailable.");
            return path;
        }

        internal static string LocalDrivePath(string path)
        {
            if (!Regex.IsMatch(path, @"\A[A-Za-z]:[\\/]"))
                throw new IOException("Connections requires an absolute Windows drive path.");
            string fullPath = Path.GetFullPath(path);
            if (new DriveInfo(Path.GetPathRoot(fullPath)).DriveType != DriveType.Fixed)
                throw new IOException("Connections requires a local fixed drive.");
            return fullPath;
        }

        internal static string KeyFileName(string id)
        {
            return id + "-key.dpapi";
        }

        private static string KeyPath(string id)
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local)) throw new IOException("Local application data is unavailable.");
            return Path.Combine(local, "AiUsage", KeyFileName(id));
        }

        public static string ReadApiKey(string id)
        {
            try { return ReadKey(KeyPath(id)); }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (SecurityException) { return null; }
            catch (CryptographicException) { return null; }
            catch (DecoderFallbackException) { return null; }
        }

        internal static string ReadKey(string path)
        {
            byte[] encrypted = ConnectionFile.Read(path, 16384);
            if (encrypted == null) return null;
            byte[] clear = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            try
            {
                string key = Utf8.GetString(clear);
                return IsKey(key) ? key : null;
            }
            finally { Array.Clear(clear, 0, clear.Length); }
        }

        internal static bool HasApiKeyFile(string id)
        {
            return ConnectionFile.IsPresent(KeyPath(id));
        }

        internal static void SaveApiKey(string id, string key)
        {
            SaveKey(KeyPath(id), key.Trim());
        }

        internal static void SaveKey(string path, string key)
        {
            if (!IsKey(key))
                throw new ArgumentException("Enter an API key without spaces or line breaks.");
            byte[] clear = Utf8.GetBytes(key);
            try
            {
                byte[] encrypted = ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser);
                ConnectionFile.Write(path, ConnectionFile.Read(path, 16384), encrypted, false);
            }
            finally { Array.Clear(clear, 0, clear.Length); }
        }

        internal static void RemoveApiKey(string id)
        {
            RemoveKey(KeyPath(id));
        }

        internal static void RemoveKey(string path)
        {
            if (ConnectionFile.IsPresent(path)) File.Delete(path);
        }

        private static bool IsKey(string key)
        {
            return key.Length > 0 && key.Length <= MaxKeyCharacters &&
                !key.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));
        }
    }

    internal static class ConnectionFile
    {
        internal const string Changed = "The file changed while Connections was open. Review its current state and try again.";

        internal static bool IsPresent(string path)
        {
            FileAttributes? attributes = GetAttributes(path);
            for (DirectoryInfo dir = new DirectoryInfo(Path.GetDirectoryName(path)); dir != null; dir = dir.Parent)
            {
                FileAttributes? parent = GetAttributes(dir.FullName);
                if (parent.HasValue && (parent.Value & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Connections cannot edit files under a linked folder.");
            }
            if (!attributes.HasValue) return false;
            if ((attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new IOException("Connections requires a regular Windows file.");
            return true;
        }

        private static FileAttributes? GetAttributes(string path)
        {
            try { return File.GetAttributes(path); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        private static FileStream OpenExisting(string path)
        {
            return IsPresent(path) ? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete) : null;
        }

        internal static byte[] Read(string path, int limit)
        {
            using (FileStream stream = OpenExisting(path))
                return Read(stream, limit);
        }

        private static byte[] Read(FileStream stream, int limit)
        {
            if (stream == null) return null;
            if (stream.Length > limit) throw new IOException("The file is larger than Connections can safely edit.");
            using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
                return reader.ReadBytes((int)stream.Length);
        }

        private static bool SameBytes(byte[] original, byte[] current)
        {
            return original == null ? current == null : current != null && original.SequenceEqual(current);
        }

        private static bool Matches(FileStream stream, byte[] expected)
        {
            return stream == null ? expected == null : expected != null && stream.Length == expected.Length &&
                SameBytes(expected, Read(stream, expected.Length));
        }

        internal static string Write(string path, byte[] original, byte[] updated, bool backUp)
        {
            string directory = Path.GetDirectoryName(path);
            IsPresent(path);
            Directory.CreateDirectory(directory);
            string suffix = Guid.NewGuid().ToString("N");
            string stage = Path.Combine(directory, ".aiusage-" + suffix + ".tmp");
            string backup = backUp && original != null ? path + ".aiusage-" + suffix + ".bak" : null;
            try
            {
                // Hold a read handle that denies in-place writes through the replacement.
                using (FileStream guard = OpenExisting(path))
                {
                    if (!Matches(guard, original)) throw new IOException(Changed);
                    using (var output = guard == null
                        ? File.Open(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                        : new FileStream(stage, FileMode.CreateNew, FileSystemRights.Write, FileShare.None,
                            4096, File.GetAttributes(path).HasFlag(FileAttributes.Encrypted)
                                ? FileOptions.Encrypted : FileOptions.None, guard.GetAccessControl()))
                    {
                        output.Write(updated, 0, updated.Length);
                        output.Flush(true);
                    }
                    // Also look up the path again in case an editor replaced the original file.
                    using (FileStream current = OpenExisting(path))
                    {
                        if (!Matches(current, original)) throw new IOException(Changed);
                        if (guard == null) File.Move(stage, path);
                        else Replace(stage, path, backup);
                    }
                }
                if (backup != null)
                {
                    bool exists;
                    bool unchanged;
                    using (FileStream previous = OpenExisting(backup))
                    {
                        exists = previous != null;
                        unchanged = Matches(previous, original);
                    }
                    if (!unchanged) RestoreConcurrentEdit(path, backup, updated, exists);
                }
                return backup;
            }
            finally
            {
                try { File.Delete(stage); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private static void Replace(string stage, string path, string backup)
        {
            try { File.Replace(stage, path, backup, false); }
            catch (IOException error)
            {
                // ReplaceFile can put the original in the backup location before a rename fails.
                if (backup != null && IsPresent(backup) && !IsPresent(path))
                {
                    try { File.Move(backup, path); }
                    catch (IOException) { throw BackupError(backup, error); }
                    catch (UnauthorizedAccessException) { throw BackupError(backup, error); }
                }
                throw;
            }
        }

        private static IOException BackupError(string backup, Exception error)
        {
            return new IOException("The settings could not be restored automatically. Check the backup at " + backup + ".", error);
        }

        private static void RestoreConcurrentEdit(string path, string backup, byte[] updated, bool hasBackup)
        {
            if (!hasBackup) throw new IOException("The settings changed during the save and the backup is unavailable.");
            string displaced = path + ".aiusage-" + Guid.NewGuid().ToString("N") + ".bak";
            try
            {
                using (FileStream current = OpenExisting(path))
                {
                    if (!Matches(current, updated)) throw new IOException(Changed);
                    // Retain anything displaced by this recovery, including another editor's save.
                    Replace(backup, path, displaced);
                }
            }
            catch (IOException error) { throw BackupError(backup, error); }
            catch (UnauthorizedAccessException error) { throw BackupError(backup, error); }
            throw new IOException("The settings changed during the save. Connections restored the concurrent edit. " +
                "A recovery copy is at " + displaced + ".");
        }
    }

    internal sealed class ClaudeConnection : StatusLineConnection
    {
        internal static string SettingsPath()
        {
            string root = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            if (string.IsNullOrEmpty(root))
                root = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
            return System.IO.Path.Combine(Connections.LocalDrivePath(root), "settings.json");
        }

        internal ClaudeConnection(string path, string executable)
            : base(path, Connections.LocalDrivePath(executable).Replace('\\', '/'), "--claude-status", false, "Claude")
        {
        }
    }

    internal sealed class AgyConnection : StatusLineConnection
    {
        internal static string SettingsPath()
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return System.IO.Path.Combine(profile, ".gemini", "antigravity-cli", "settings.json");
        }

        internal AgyConnection(string path, string executable)
            : base(path, WindowsExecutable(executable), "--agy-status", true, "Antigravity CLI")
        {
        }

        private static string WindowsExecutable(string executable)
        {
            string path = Connections.LocalDrivePath(executable);
            // cmd /c can strip the executable quotes when the command contains these characters.
            if (path.IndexOfAny(new[] { '&', '^', '|', '<', '>' }) >= 0)
                throw new IOException("Move AiUsage to a folder without cmd.exe metacharacters and reopen Connections.");
            return path;
        }
    }

    internal abstract class StatusLineConnection
    {
        internal const int MaxSettingsBytes = 4 * 1024 * 1024;
        private const string StatusLine = "statusLine";
        private const string StackWithDefault = "stack_with_default";
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private readonly byte[] original;
        private readonly string source;
        private readonly bool bom;
        private readonly List<JsonMember> members;
        private readonly int statusIndex;
        private readonly string command;
        private readonly bool stackWithDefault;
        private readonly string provider;
        internal readonly string Path;
        internal readonly bool Installed;
        internal bool CanEnable { get { return statusIndex < 0; } }

        protected StatusLineConnection(string path, string executable, string argument, bool stackWithDefault, string provider)
        {
            Path = Connections.LocalDrivePath(path);
            if (executable.IndexOfAny(new[] { '"', '$', '`', '!', '%' }) >= 0 || executable.Any(char.IsControl))
                throw new IOException("Move AiUsage to a folder without shell expansion characters and reopen Connections.");
            command = "\"" + executable + "\" " + argument;
            this.stackWithDefault = stackWithDefault;
            this.provider = provider;
            original = ConnectionFile.Read(Path, MaxSettingsBytes);
            bom = original != null && original.Length >= 3 &&
                original[0] == 0xef && original[1] == 0xbb && original[2] == 0xbf;
            int offset = bom ? 3 : 0;
            try { source = original == null ? "{}" : Utf8.GetString(original, offset, original.Length - offset); }
            catch (DecoderFallbackException) { throw new FormatException(provider + " settings must be UTF-8 JSON."); }
            members = new JsonSettings(source).ReadRoot();
            statusIndex = members.FindIndex(member => member.Name == StatusLine);
            Installed = statusIndex >= 0 && IsOurs(members[statusIndex]);
        }

        private bool IsOurs(JsonMember entry)
        {
            if (source[entry.ValueStart] != '{') return false;
            string value = source.Substring(entry.ValueStart, entry.End - entry.ValueStart);
            var fields = new JsonSettings(value).ReadRoot();
            if (fields.Count != (stackWithDefault ? 3 : 2)) return false;
            return fields.Exists(field => field.Name == "type" && field.StringValue(value) == "command") &&
                fields.Exists(field => field.Name == "command" && field.StringValue(value) == command) &&
                (!stackWithDefault || fields.Exists(field => field.Name == StackWithDefault &&
                    field.End - field.ValueStart == 4 && string.CompareOrdinal(value, field.ValueStart, "true", 0, 4) == 0));
        }

        internal string Write(bool enable)
        {
            string updated;
            if (enable)
            {
                if (!CanEnable) throw new IOException(provider + " already has a status line in its Windows user settings.");
                string entry = "\"statusLine\": {\"type\": \"command\", \"command\": " +
                    new JavaScriptSerializer().Serialize(command) +
                    (stackWithDefault ? ", \"" + StackWithDefault + "\": true}" : "}");
                if (original == null) updated = "{\r\n  " + entry + "\r\n}\r\n";
                else if (members.Count == 0)
                {
                    int open = source.IndexOf('{');
                    updated = source.Insert(open + 1, entry);
                }
                else
                {
                    int first = members[0].Start;
                    int open = source.IndexOf('{');
                    updated = source.Insert(first, entry + "," + source.Substring(open + 1, first - open - 1));
                }
            }
            else
            {
                if (!Installed) throw new IOException("AiUsage does not own this " + provider + " status line.");
                JsonMember entry = members[statusIndex];
                int start = entry.Start;
                int end = entry.End;
                if (statusIndex + 1 < members.Count) end = members[statusIndex + 1].Start;
                else if (statusIndex > 0) start = members[statusIndex - 1].End;
                updated = source.Remove(start, end - start);
            }

            new JsonSettings(updated).ReadRoot();
            byte[] encoded = Utf8.GetBytes(bom ? "\ufeff" + updated : updated);
            if (encoded.Length > MaxSettingsBytes) throw new IOException("The updated settings would exceed the size limit.");
            return ConnectionFile.Write(Path, original, encoded, true);
        }
    }

    // Validate strict JSON and retain the source ranges needed to edit one member in place.
    internal sealed class JsonSettings
    {
        private static readonly Regex Quoted = new Regex(
            "\\G\"(?:[^\"\\\\\\x00-\\x1f]|\\\\(?:[\"\\\\/bfnrt]|u[0-9a-fA-F]{4}))*\"",
            RegexOptions.CultureInvariant);
        private static readonly Regex Scalar = new Regex(
            @"\G(?:true|false|null|-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?)",
            RegexOptions.CultureInvariant);
        private static readonly Regex Escape = new Regex(@"\\(?:u([0-9a-fA-F]{4})|.)", RegexOptions.CultureInvariant);
        private readonly string source;
        private int position;

        internal JsonSettings(string source) { this.source = source; }

        internal List<JsonMember> ReadRoot()
        {
            var members = new List<JsonMember>();
            Object(0, members);
            Space();
            if (position != source.Length) throw Invalid();
            return members;
        }

        private void Object(int depth, List<JsonMember> members)
        {
            Require('{');
            if (Take('}')) return;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            do
            {
                Space();
                int start = position;
                string name = DecodeString(Match(Quoted).Value);
                if (!keys.Add(name)) throw Invalid();
                Require(':');
                Space();
                int valueStart = position;
                Value(depth + 1);
                if (members != null) members.Add(new JsonMember(name, start, valueStart, position));
            } while (Take(','));
            Require('}');
        }

        private void Value(int depth)
        {
            if (depth > 64) throw Invalid();
            Space();
            if (position == source.Length) throw Invalid();
            switch (source[position])
            {
                case '{': Object(depth, null); break;
                case '[':
                    Require('[');
                    if (Take(']')) break;
                    do { Value(depth + 1); } while (Take(','));
                    Require(']');
                    break;
                case '"': Match(Quoted); break;
                default: Match(Scalar); break;
            }
        }

        private Match Match(Regex pattern)
        {
            Match match = pattern.Match(source, position);
            if (!match.Success) throw Invalid();
            position += match.Length;
            return match;
        }

        internal static string DecodeString(string token)
        {
            return Escape.Replace(token.Substring(1, token.Length - 2), match =>
            {
                if (match.Groups[1].Success) return ((char)Convert.ToInt32(match.Groups[1].Value, 16)).ToString();
                const string codes = "bfnrt";
                int index = codes.IndexOf(match.Value[1]);
                return index < 0 ? match.Value.Substring(1) : "\b\f\n\r\t".Substring(index, 1);
            });
        }

        private bool Take(char expected)
        {
            Space();
            if (position == source.Length || source[position] != expected) return false;
            position++;
            return true;
        }

        private void Require(char expected) { if (!Take(expected)) throw Invalid(); }

        private void Space()
        {
            while (position < source.Length && " \t\r\n".IndexOf(source[position]) >= 0) position++;
        }

        private static FormatException Invalid()
        {
            return new FormatException("Settings must contain one valid JSON object with unique property names.");
        }
    }

    internal sealed class JsonMember
    {
        internal readonly string Name;
        internal readonly int Start;
        internal readonly int ValueStart;
        internal readonly int End;

        internal JsonMember(string name, int start, int valueStart, int end)
        {
            Name = name;
            Start = start;
            ValueStart = valueStart;
            End = end;
        }

        internal string StringValue(string source)
        {
            return source[ValueStart] == '"'
                ? JsonSettings.DecodeString(source.Substring(ValueStart, End - ValueStart)) : null;
        }
    }

    internal sealed class ConnectionsForm : SettingsDialog
    {
        private readonly ApiKeyRow[] keys;
        private readonly Button toggle;
        private readonly Button agyToggle;
        private readonly Label claudeState;
        private readonly Label agyState;
        private StatusLineConnection claude;
        private StatusLineConnection agy;

        // Providers whose key was saved while this window was open.
        internal readonly HashSet<string> SavedKeys = new HashSet<string>();

        private sealed class ApiKeyRow
        {
            public string Id, Name, Variable;
            public TextBox Key;
            public Button Save, Remove;
            public Label State;
        }

        public ConnectionsForm()
        {
            SuspendLayout();
            Text = "Connections";
            Name = "ConnectionsForm";
            ClientSize = new Size(688, 638);

            AddLabel(this, "Connections", SettingsTheme.Font(25F, FontStyle.Bold, true), ForeColor, 24, 13, 640, 44);
            AddLabel(this, "Claude and Codex use OMP automatically when available in WSL.",
                Font, SettingsTheme.Muted, 25, 61, 638, 30);

            Font sectionFont = SettingsTheme.Font(14F, FontStyle.Bold, true);
            var apiKeys = AddSection(94, 189, 0);
            keys = new[]
            {
                AddKeyRow(apiKeys, sectionFont, "deepseek", "DeepSeek", "DEEPSEEK_API_KEY", 10, 0),
                AddKeyRow(apiKeys, sectionFont, "openrouter", "OpenRouter", "OPENROUTER_API_KEY", 98, 3)
            };

            var fallback = AddSection(295, 132, 1);
            AddLabel(fallback, "Claude Code on Windows", sectionFont, ForeColor, 18, 11, 602, 30);
            AddLabel(fallback, "Use this fallback if OMP is unavailable. It updates after Claude Code responses. Enabling edits Windows user settings and backs up the existing file.",
                Font, SettingsTheme.Muted, 18, 43, 603, 36);
            claudeState = AddLabel(fallback, "", Font, SettingsTheme.Accent, 18, 84, 394, 38);
            claudeState.TextAlign = ContentAlignment.MiddleLeft;
            toggle = AddButton(fallback, "&Enable Windows feed", 424, 80, 198, false, 0);
            toggle.Click += delegate
            {
                ToggleStatusLine(claude, "Claude Code on Windows", "", RefreshClaude);
            };

            var antigravity = AddSection(439, 132, 2);
            AddLabel(antigravity, "Antigravity CLI on Windows", sectionFont, ForeColor, 18, 11, 602, 30);
            AddLabel(antigravity, "Record new token usage locally via the CLI status line. Enabling edits Windows user settings and backs up the existing file.",
                Font, SettingsTheme.Muted, 18, 43, 603, 36);
            agyState = AddLabel(antigravity, "", Font, SettingsTheme.Accent, 18, 84, 394, 38);
            agyState.TextAlign = ContentAlignment.MiddleLeft;
            agyToggle = AddButton(antigravity, "Enable token &capture", 424, 80, 198, false, 0);
            agyToggle.Click += delegate
            {
                ToggleStatusLine(agy, "Antigravity CLI on Windows",
                    "\n\nThe CLI will run AiUsage alongside its built-in status line. AiUsage stores a hashed conversation ID, sample time, model, token totals, and any reported cost estimate on this PC. History starts with new usage after the first sample.",
                    RefreshAgy);
            };

            var close = AddButton(this, "Close", 560, 584, 104, false, 3);
            close.DialogResult = DialogResult.Cancel;
            CancelButton = close;
            ActiveControl = close;
            CompleteLayout();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            foreach (ApiKeyRow row in keys) RefreshKey(row);
            RefreshClaude();
            RefreshAgy();
        }

        private ApiKeyRow AddKeyRow(Panel section, Font font, string id, string name, string variable, int top, int tab)
        {
            var row = new ApiKeyRow { Id = id, Name = name, Variable = variable };
            AddLabel(section, name, font, ForeColor, 18, top, 122, 31).TextAlign = ContentAlignment.MiddleLeft;
            row.State = AddLabel(section, "", Font, SettingsTheme.Muted, 142, top + 1, 480, 31);
            row.State.TextAlign = ContentAlignment.MiddleLeft;
            var field = new SettingsTextField(name + " API key", true, 1024)
            {
                Location = new Point(18, top + 35), Size = new Size(348, 40), TabIndex = tab
            };
            row.Key = field.Input;
            row.Key.Name = name + "Key";
            section.Controls.Add(field);
            row.Save = AddButton(section, "Save key", 379, top + 35, 110, true, tab + 1);
            row.Save.AccessibleName = "Save " + name + " key";
            row.Save.Enabled = false;
            row.Key.TextChanged += delegate { row.Save.Enabled = row.Key.TextLength != 0; };
            row.Save.Click += delegate { SaveKey(row); };
            row.Remove = AddButton(section, "Remove key", 502, top + 35, 120, false, tab + 2);
            row.Remove.AccessibleName = "Remove " + name + " key";
            row.Remove.Click += delegate { RemoveKey(row); };
            return row;
        }

        private Panel AddSection(int top, int height, int tab)
        {
            var panel = new Panel
            {
                Location = new Point(24, top), Size = new Size(640, height),
                BackColor = SettingsTheme.Surface, TabIndex = tab
            };
            Controls.Add(panel);
            return panel;
        }

        private static Label AddLabel(Control parent, string message, Font font, Color color,
            int x, int y, int width, int height)
        {
            var label = new Label
            {
                Text = message, Font = font, ForeColor = color, UseMnemonic = false,
                Location = new Point(x, y), Size = new Size(width, height)
            };
            parent.Controls.Add(label);
            return label;
        }

        private static Button AddButton(Control parent, string caption, int x, int y, int width, bool primary, int tab)
        {
            var button = new SettingsButton(caption, primary)
            {
                Location = new Point(x, y), Size = new Size(width, 40), TabIndex = tab
            };
            parent.Controls.Add(button);
            return button;
        }

        private static void RefreshKey(ApiKeyRow row)
        {
            try
            {
                row.Remove.Enabled = Connections.HasApiKeyFile(row.Id);
                bool environmentKey = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(row.Variable));
                row.State.Text = environmentKey
                    ? "Using " + row.Variable + "." + (row.Remove.Enabled ? " A local key is also saved." : "")
                    : row.Remove.Enabled ? "A key is saved and encrypted for your Windows account."
                    : "Paste an API key. Windows encrypts it for your account.";
            }
            catch (Exception error)
            {
                if (!IsConnectionError(error)) throw;
                row.Remove.Enabled = false;
                row.State.Text = "Windows could not check the local key file.";
            }
        }

        private void RefreshClaude()
        {
            claude = RefreshStatusLine(toggle, claudeState, "Windows feed", "&Enable Windows feed", "&Disable Windows feed",
                () => new ClaudeConnection(ClaudeConnection.SettingsPath(), Connections.HostExecutablePath()));
        }

        private void RefreshAgy()
        {
            agy = RefreshStatusLine(agyToggle, agyState, "Token capture", "Enable token &capture", "Disable token &capture",
                () => new AgyConnection(AgyConnection.SettingsPath(), Connections.HostExecutablePath()));
        }

        private static StatusLineConnection RefreshStatusLine(Button button, Label state, string feed,
            string enableCaption, string disableCaption, Func<StatusLineConnection> read)
        {
            try
            {
                StatusLineConnection connection = read();
                button.Enabled = connection.Installed || connection.CanEnable;
                button.Text = connection.Installed ? disableCaption : enableCaption;
                state.ForeColor = connection.Installed ? SettingsTheme.Accent : SettingsTheme.Muted;
                state.Text = connection.Installed ? feed + " enabled"
                    : connection.CanEnable ? feed + " off" : "A custom status line is already configured.";
                return connection;
            }
            catch (Exception error)
            {
                if (!IsConnectionError(error)) throw;
                button.Enabled = false;
                button.Text = enableCaption;
                state.ForeColor = SettingsTheme.Muted;
                state.Text = error is FormatException ? "Windows settings use an unsupported format."
                    : "Windows settings unavailable.";
                return null;
            }
        }

        private void SaveKey(ApiKeyRow row)
        {
            try
            {
                Connections.SaveApiKey(row.Id, row.Key.Text);
                SavedKeys.Add(row.Id);
                row.Key.Clear();
                RefreshKey(row);
            }
            catch (Exception error)
            {
                if (!IsConnectionError(error)) throw;
                SettingsNotice.Show(this, row.Name, error is ArgumentException
                    ? "Enter an API key without spaces or line breaks."
                    : "Windows could not save the encrypted key. Check access to your local application data folder.");
            }
        }

        private void RemoveKey(ApiKeyRow row)
        {
            try
            {
                Connections.RemoveApiKey(row.Id);
                SavedKeys.Remove(row.Id);
                row.Key.Clear();
                RefreshKey(row);
            }
            catch (Exception error)
            {
                if (!IsConnectionError(error)) throw;
                SettingsNotice.Show(this, row.Name, "Windows could not remove the saved key. Check access to your local application data folder.");
            }
        }

        private void ToggleStatusLine(StatusLineConnection connection, string provider, string disclosure, Action refresh)
        {
            bool enable = !connection.Installed;
            if (SettingsNotice.Show(this, provider, (enable ? "Add the AiUsage status line to " : "Remove the AiUsage status line from ") +
                connection.Path + "?\n\nConnections saves a backup of the existing settings alongside the file." +
                (enable ? disclosure : ""), enable ? "Enable" : "Disable") != DialogResult.OK) return;

            try { connection.Write(enable); }
            catch (Exception error)
            {
                if (!IsConnectionError(error)) throw;
                SettingsNotice.Show(this, provider, error.Message);
            }
            finally { refresh(); }
        }

        private static bool IsConnectionError(Exception error)
        {
            return error is IOException || error is UnauthorizedAccessException || error is ArgumentException ||
                error is FormatException || error is NotSupportedException || error is SecurityException ||
                error is CryptographicException;
        }
    }
}
