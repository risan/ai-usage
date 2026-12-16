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

        private static string KeyPath
        {
            get
            {
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrEmpty(local)) throw new IOException("Local application data is unavailable.");
                return Path.Combine(local, "AiUsage", "deepseek-key.dpapi");
            }
        }

        public static string ReadDeepSeekKey()
        {
            try { return ReadKey(KeyPath); }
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

        internal static bool HasDeepSeekKeyFile()
        {
            return ConnectionFile.IsPresent(KeyPath);
        }

        internal static void SaveDeepSeekKey(string key)
        {
            SaveKey(KeyPath, key.Trim());
        }

        internal static void SaveKey(string path, string key)
        {
            if (!IsKey(key))
                throw new ArgumentException("Enter a DeepSeek API key without spaces or line breaks.");
            byte[] clear = Utf8.GetBytes(key);
            try
            {
                byte[] encrypted = ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser);
                ConnectionFile.Write(path, ConnectionFile.Read(path, 16384), encrypted, false);
            }
            finally { Array.Clear(clear, 0, clear.Length); }
        }

        internal static void RemoveDeepSeekKey()
        {
            RemoveKey(KeyPath);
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

    internal sealed class ConnectionsForm : Form
    {
        private static readonly Color Ink = Color.FromArgb(15, 23, 38);
        private static readonly Color Navy = Color.FromArgb(25, 38, 56);
        private static readonly Color Line = Color.FromArgb(58, 77, 98);
        private static readonly Color Paper = Color.FromArgb(238, 244, 249);
        private static readonly Color Muted = Color.FromArgb(175, 192, 211);
        private static readonly Color Mint = Color.FromArgb(139, 234, 199);

        private readonly TextBox key;
        private readonly Button save;
        private readonly Button remove;
        private readonly Button toggle;
        private readonly Button agyToggle;
        private readonly Label keyState;
        private readonly Label claudeState;
        private readonly Label agyState;
        private StatusLineConnection claude;
        private StatusLineConnection agy;
        private readonly Font bodyFont = new Font("Segoe UI", 9.5F);
        private readonly Font sectionFont = new Font("Segoe UI", 11F, FontStyle.Bold);
        private readonly Font titleFont = new Font("Segoe UI", 21F, FontStyle.Bold);

        public ConnectionsForm()
        {
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = bodyFont;
            Text = "Connections";
            ClientSize = new Size(554, 533);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Ink;
            ForeColor = Paper;

            AddLabel(this, "Connections", titleFont, Paper, 22, 12, 510, 40);
            AddLabel(this, "Claude and Codex use OMP automatically when available in WSL.",
                Font, Muted, 24, 57, 506, 32);

            var deepSeek = AddSection(90, 129, 0);
            AddLabel(deepSeek, "DeepSeek", sectionFont, Paper, 14, 9, 480, 24);
            keyState = AddLabel(deepSeek, "", Font, Muted, 14, 37, 478, 38);
            key = new TextBox
            {
                AccessibleName = "DeepSeek API key", UseSystemPasswordChar = true, MaxLength = 1024,
                BorderStyle = BorderStyle.FixedSingle, BackColor = Ink, ForeColor = Paper,
                Location = new Point(14, 86), Size = new Size(241, 25), TabIndex = 0
            };
            key.TextChanged += delegate { save.Enabled = key.TextLength != 0; };
            deepSeek.Controls.Add(key);
            save = AddButton(deepSeek, "&Save key", 264, 80, 104, true, 1);
            save.Enabled = false;
            save.Click += delegate { SaveKey(); };
            remove = AddButton(deepSeek, "&Remove key", 376, 80, 115, false, 2);
            remove.Click += delegate { RemoveKey(); };

            var fallback = AddSection(229, 120, 1);
            AddLabel(fallback, "Claude Code on Windows", sectionFont, Paper, 14, 9, 480, 24);
            AddLabel(fallback, "Use this fallback if OMP is unavailable. It updates after Claude Code responses. Enabling edits Windows user settings and backs up the existing file.",
                Font, Muted, 14, 36, 477, 38);
            claudeState = AddLabel(fallback, "", Font, Mint, 14, 77, 295, 36);
            toggle = AddButton(fallback, "&Enable Windows feed", 319, 76, 172, false, 0);
            toggle.Click += delegate
            {
                ToggleStatusLine(claude, "Claude Code on Windows", "", RefreshClaude);
            };

            var antigravity = AddSection(359, 120, 2);
            AddLabel(antigravity, "Antigravity CLI on Windows", sectionFont, Paper, 14, 9, 480, 24);
            AddLabel(antigravity, "Record new token usage locally via the CLI status line. Enabling edits Windows user settings and backs up the existing file.",
                Font, Muted, 14, 36, 477, 38);
            agyState = AddLabel(antigravity, "", Font, Mint, 14, 77, 295, 36);
            agyToggle = AddButton(antigravity, "Enable token &capture", 319, 76, 172, false, 0);
            agyToggle.Click += delegate
            {
                ToggleStatusLine(agy, "Antigravity CLI on Windows",
                    "\n\nThe CLI will run AiUsage alongside its built-in status line. AiUsage stores a hashed conversation ID, sample time, model, token totals, and any reported cost estimate on this PC. History starts with new usage after the first sample.",
                    RefreshAgy);
            };

            var close = AddButton(this, "Close", 443, 489, 88, false, 3);
            close.DialogResult = DialogResult.Cancel;
            CancelButton = close;
            ActiveControl = close;
            ResumeLayout(false);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            RefreshDeepSeek();
            RefreshClaude();
            RefreshAgy();
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                bodyFont.Dispose();
                sectionFont.Dispose();
                titleFont.Dispose();
            }
        }

        private Panel AddSection(int top, int height, int tab)
        {
            var panel = new Panel
            {
                Location = new Point(23, top), Size = new Size(508, height), BackColor = Navy, TabIndex = tab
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
            var button = new ConnectionButton
            {
                Text = caption, BackColor = primary ? Mint : Navy, ForeColor = primary ? Ink : Paper,
                FlatStyle = FlatStyle.Flat, Location = new Point(x, y), Size = new Size(width, 35),
                UseVisualStyleBackColor = false, TabIndex = tab
            };
            button.FlatAppearance.BorderColor = primary ? Mint : Line;
            button.FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(171, 247, 220) : Line;
            parent.Controls.Add(button);
            return button;
        }

        private sealed class ConnectionButton : Button
        {
            protected override void OnPaint(PaintEventArgs e)
            {
                if (Enabled)
                {
                    base.OnPaint(e);
                    return;
                }
                e.Graphics.Clear(Navy);
                using (var pen = new Pen(Line))
                    e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
                TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, Muted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.HidePrefix);
            }
        }

        private void RefreshDeepSeek()
        {
            try
            {
                remove.Enabled = Connections.HasDeepSeekKeyFile();
                bool environmentKey = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY"));
                keyState.Text = environmentKey
                    ? "Using DEEPSEEK_API_KEY from the environment. " + (remove.Enabled ? "A local key is also saved." : "")
                    : remove.Enabled ? "A key is saved and encrypted for your Windows account."
                    : "Paste an API key to show your balance. Windows encrypts it for your account.";
            }
            catch (Exception error)
            {
                if (!IsConnectionError(error)) throw;
                remove.Enabled = false;
                keyState.Text = "Windows could not check the local key file.";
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
                state.ForeColor = connection.Installed ? Mint : Muted;
                state.Text = connection.Installed ? feed + " enabled"
                    : connection.CanEnable ? feed + " off" : "A custom status line is already configured.";
                return connection;
            }
            catch (Exception error)
            {
                if (!IsConnectionError(error)) throw;
                button.Enabled = false;
                button.Text = enableCaption;
                state.ForeColor = Muted;
                state.Text = error is FormatException ? "Windows settings use an unsupported format."
                    : "Windows settings unavailable.";
                return null;
            }
        }

        private void SaveKey()
        {
            try
            {
                Connections.SaveDeepSeekKey(key.Text);
                key.Clear();
                RefreshDeepSeek();
            }
            catch (Exception error)
            {
                if (!IsConnectionError(error)) throw;
                MessageBox.Show(this, error is ArgumentException
                    ? "Enter a DeepSeek API key without spaces or line breaks."
                    : "Windows could not save the encrypted key. Check access to your local application data folder.",
                    "DeepSeek", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void RemoveKey()
        {
            try
            {
                Connections.RemoveDeepSeekKey();
                key.Clear();
                RefreshDeepSeek();
            }
            catch (Exception error)
            {
                if (!IsConnectionError(error)) throw;
                MessageBox.Show(this, "Windows could not remove the saved key. Check access to your local application data folder.",
                    "DeepSeek", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void ToggleStatusLine(StatusLineConnection connection, string provider, string disclosure, Action refresh)
        {
            bool enable = !connection.Installed;
            if (MessageBox.Show(this, (enable ? "Add the AiUsage status line to " : "Remove the AiUsage status line from ") +
                connection.Path + "?\n\nConnections saves a backup of the existing settings alongside the file." +
                (enable ? disclosure : ""), provider, MessageBoxButtons.OKCancel, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) != DialogResult.OK) return;

            try { connection.Write(enable); }
            catch (Exception error)
            {
                if (!IsConnectionError(error)) throw;
                MessageBox.Show(this, error.Message, provider, MessageBoxButtons.OK, MessageBoxIcon.Warning);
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
