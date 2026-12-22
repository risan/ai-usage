using System;
using System.Collections;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Runtime.InteropServices;

namespace AiUsage.Smoke
{
    internal static class Smoke
    {
        private const BindingFlags InstanceFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const int MaximumIdleCpuPercent = 15;
        private const int MaximumGdiGrowth = 12;

        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                return Run(ParseArguments(args));
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("Smoke harness failed: " + Unwrap(error).Message);
                return 1;
            }
        }

        private static int Run(Options options)
        {
            string executablePath = Path.GetFullPath(options.ExecutablePath);
            string outputDirectory = Path.GetFullPath(options.OutputPath);
            if (!File.Exists(executablePath))
                throw new FileNotFoundException("Build AiUsage.exe before running the smoke harness.", executablePath);

            Directory.CreateDirectory(outputDirectory);
            string configDirectory = CreateTemporaryDirectory("AiUsage-Smoke-Config-");
            MemorySnapshot startupMemory = null;
            MemorySnapshot warmMemory = null;
            MemorySnapshot finalMemory = null;
            long startupMilliseconds = 0;
            long warmMilliseconds = 0;
            double idleCpuPercent = 0;
            int gdiBefore = 0;
            int gdiPeak = 0;
            int gdiAfter = 0;
            long assemblyLoadMilliseconds = 0;
            Size expandedSize = Size.Empty;
            Size compactSize = Size.Empty;
            bool wasRun = false;

            object state = null;
            Form dashboard = null;
            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                var assemblyLoad = Stopwatch.StartNew();
                Assembly app = Assembly.LoadFrom(executablePath);
                assemblyLoad.Stop();
                assemblyLoadMilliseconds = assemblyLoad.ElapsedMilliseconds;

                string[] providerIds = new[] { "claude", "codex", "google", "deepseek", "openrouter" };
                WarmupSample warmup = WarmupUi(app, configDirectory, providerIds);
                startupMilliseconds = warmup.StartupMilliseconds;
                startupMemory = warmup.StartupMemory;
                gdiBefore = warmup.GdiAfter;
                gdiPeak = warmup.GdiPeak;

                Type stateType = app.GetType("AiUsage.AppState", true);
                state = CreateInstance(stateType, new object[] { configDirectory });

                Type dashboardType = app.GetType("AiUsage.Dashboard", true);
                Type settingsType = app.GetType("AiUsage.SettingsForm", true);
                Type connectionsType = app.GetType("AiUsage.ConnectionsForm", true);
                ConstructorInfo settingsConstructor = FindSettingsConstructor(settingsType);
                object preferences = PrepareState(state, app, settingsConstructor, providerIds);

                dashboard = (Form)CreateInstance(dashboardType, new object[] { state });
                InvokeWithArgument(state, "Attach", dashboard);
                InvokeNoArguments(dashboard, "RefreshView");
                RenderSample expanded = CaptureForm(dashboard, Path.Combine(outputDirectory, "dashboard-expanded.png"), true);
                expandedSize = expanded.Size;
                UpdateGdiPeak(ref gdiPeak);

                InvokeNoArguments(dashboard, "ToggleCompact");
                AssertBoolean(state, "Compact", true, "ToggleCompact did not switch to compact state.");
                RenderSample compact = CaptureForm(dashboard, Path.Combine(outputDirectory, "dashboard-compact.png"), true);
                compactSize = compact.Size;
                warmMilliseconds += compact.ElapsedMilliseconds;
                UpdateGdiPeak(ref gdiPeak);

                InvokeNoArguments(dashboard, "ToggleCompact");
                AssertBoolean(state, "Compact", false, "ToggleCompact did not restore expanded state.");
                InvokeNoArguments(dashboard, "RefreshView");
                Application.DoEvents();

                object settings = CreateSettingsForm(settingsConstructor, preferences);
                warmMilliseconds += CaptureAndDisposeForm((Form)settings,
                    Path.Combine(outputDirectory, "settings.png"));
                UpdateGdiPeak(ref gdiPeak);

                warmMilliseconds += CaptureConnectionsForm(connectionsType, configDirectory,
                    Path.Combine(outputDirectory, "connections.png"));
                UpdateGdiPeak(ref gdiPeak);

                warmMemory = ReadMemory();
                idleCpuPercent = MeasureIdleCpu(options.IdleSeconds);
                wasRun = true;
            }
            finally
            {
                DisposeObject(dashboard);
                DisposeObject(state);
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                gdiAfter = GetGdiObjectCount();
                finalMemory = ReadMemory();
                DeleteTemporaryDirectory(configDirectory);
            }

            if (!wasRun)
                throw new InvalidOperationException("The synthetic smoke pass did not complete.");
            if (expandedSize == compactSize)
                throw new InvalidOperationException("Expanded and compact dashboard renders have identical dimensions.");

            Console.WriteLine("Images: " + outputDirectory);
            Console.WriteLine("App assembly load: " + assemblyLoadMilliseconds + " ms");
            Console.WriteLine("Dashboard startup through first render (cold pass): " + startupMilliseconds + " ms");
            Console.WriteLine("Warm render time (compact, settings, connections): " + warmMilliseconds + " ms total");
            Console.WriteLine("Dashboard sizes: expanded " + FormatSize(expandedSize) + ", compact " + FormatSize(compactSize));
            PrintMemory("After first dashboard render", startupMemory);
            PrintMemory("After warm renders", warmMemory);
            PrintMemory("After disposal", finalMemory);
            Console.WriteLine("GDI objects: steady baseline " + gdiBefore + ", peak " + gdiPeak + ", after measured pass " + gdiAfter);
            Console.WriteLine("Idle CPU: " + idleCpuPercent.ToString("F2", CultureInfo.InvariantCulture) + "% of one logical CPU");

            if (gdiAfter > gdiBefore + MaximumGdiGrowth)
                throw new InvalidOperationException("GDI object count grew by more than " + MaximumGdiGrowth + " after disposal.");
            if (idleCpuPercent > MaximumIdleCpuPercent)
                throw new InvalidOperationException("Idle CPU exceeded " + MaximumIdleCpuPercent + "% of one logical CPU.");

            Console.WriteLine("Synthetic UI smoke: PASS");
            if (options.Diagnose)
                RunDiagnose(executablePath, options.DiagnoseTimeoutSeconds);

            return 0;
        }

        private static Options ParseArguments(string[] args)
        {
            var options = new Options
            {
                IdleSeconds = 2,
                DiagnoseTimeoutSeconds = 60
            };

            for (int index = 0; index < args.Length; index++)
            {
                string argument = args[index];
                if (argument == "--diagnose")
                {
                    options.Diagnose = true;
                }
                else if (argument == "--app")
                {
                    options.ExecutablePath = RequireValue(args, ref index, argument);
                }
                else if (argument == "--output")
                {
                    options.OutputPath = RequireValue(args, ref index, argument);
                }
                else if (argument == "--idle-seconds")
                {
                    options.IdleSeconds = ParseInteger(RequireValue(args, ref index, argument), argument, 1, 60);
                }
                else if (argument == "--diagnose-timeout-seconds")
                {
                    options.DiagnoseTimeoutSeconds = ParseInteger(
                        RequireValue(args, ref index, argument), argument, 1, 600);
                }
                else
                {
                    throw new ArgumentException("Unknown argument: " + argument);
                }
            }

            if (string.IsNullOrWhiteSpace(options.ExecutablePath))
                throw new ArgumentException("Missing --app path.");
            if (string.IsNullOrWhiteSpace(options.OutputPath))
                throw new ArgumentException("Missing --output directory.");
            return options;
        }

        private static string RequireValue(string[] args, ref int index, string name)
        {
            if (index + 1 >= args.Length)
                throw new ArgumentException("Missing value for " + name + ".");
            index++;
            return args[index];
        }

        private static int ParseInteger(string value, string name, int minimum, int maximum)
        {
            int result;
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out result) ||
                result < minimum || result > maximum)
                throw new ArgumentException(name + " must be between " + minimum + " and " + maximum + ".");
            return result;
        }

        private static object CreateInstance(Type type, object[] arguments)
        {
            try
            {
                return Activator.CreateInstance(type, InstanceFlags, null, arguments, CultureInfo.InvariantCulture);
            }
            catch (MissingMethodException error)
            {
                throw new InvalidOperationException("No matching constructor was found for " + type.FullName + ".", error);
            }
        }

        private static ConstructorInfo FindSettingsConstructor(Type settingsType)
        {
            foreach (ConstructorInfo constructor in settingsType.GetConstructors(InstanceFlags))
            {
                ParameterInfo[] parameters = constructor.GetParameters();
                if (parameters.Length == 1 && parameters[0].ParameterType.Name == "Preferences")
                    return constructor;
            }
            throw new MissingMethodException(settingsType.FullName, ".ctor(Preferences)");
        }

        private static object CreateSettingsForm(ConstructorInfo constructor, object preferences)
        {
            return constructor.Invoke(new[] { preferences });
        }

        private static object PrepareState(object state, Assembly app, ConstructorInfo settingsConstructor, string[] providerIds)
        {
            object preferences = GetMember(state, "preferences");
            if (preferences == null || !settingsConstructor.GetParameters()[0].ParameterType.IsInstanceOfType(preferences))
                throw new InvalidOperationException("AppState.preferences is unavailable or has an unexpected type.");

            SetMember(preferences, "EnabledIds", providerIds);
            SetMember(preferences, "Compact", false);
            SetMember(preferences, "Pinned", false);
            SetMember(state, "Compact", false);
            SetMember(state, "Pinned", false);
            SeedSyntheticData(state, app, providerIds);
            AssertBoolean(state, "Compact", false, "The isolated state must start expanded.");
            return preferences;
        }

        private static WarmupSample WarmupUi(Assembly app, string configDirectory, string[] providerIds)
        {
            var startup = Stopwatch.StartNew();
            int peak = GetGdiObjectCount();
            long startupMilliseconds = 0;
            MemorySnapshot startupMemory = null;
            object state = null;
            Form dashboard = null;

            Type stateType = app.GetType("AiUsage.AppState", true);
            Type dashboardType = app.GetType("AiUsage.Dashboard", true);
            Type settingsType = app.GetType("AiUsage.SettingsForm", true);
            Type connectionsType = app.GetType("AiUsage.ConnectionsForm", true);
            ConstructorInfo settingsConstructor = FindSettingsConstructor(settingsType);
            try
            {
                state = CreateInstance(stateType, new object[] { Path.Combine(configDirectory, "warmup") });
                object preferences = PrepareState(state, app, settingsConstructor, providerIds);
                dashboard = (Form)CreateInstance(dashboardType, new[] { state });
                InvokeWithArgument(state, "Attach", dashboard);
                InvokeNoArguments(dashboard, "RefreshView");
                CaptureForm(dashboard, null, true);
                startup.Stop();
                startupMilliseconds = startup.ElapsedMilliseconds;
                startupMemory = ReadMemory();
                UpdateGdiPeak(ref peak);

                InvokeNoArguments(dashboard, "ToggleCompact");
                AssertBoolean(state, "Compact", true, "Warm-up compact switch failed.");
                CaptureForm(dashboard, null, true);
                UpdateGdiPeak(ref peak);
                InvokeNoArguments(dashboard, "ToggleCompact");
                AssertBoolean(state, "Compact", false, "Warm-up expand switch failed.");

                CaptureAndDisposeForm((Form)CreateSettingsForm(settingsConstructor, preferences), null);
                UpdateGdiPeak(ref peak);
                CaptureConnectionsForm(connectionsType, configDirectory, null);
                UpdateGdiPeak(ref peak);
            }
            finally
            {
                DisposeObject(dashboard);
                DisposeObject(state);
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }

            return new WarmupSample
            {
                StartupMilliseconds = startupMilliseconds,
                StartupMemory = startupMemory,
                GdiPeak = peak,
                GdiAfter = GetGdiObjectCount()
            };
        }

        private static void SeedSyntheticData(object state, Assembly app, string[] providerIds)
        {
            object history = GetMember(state, "History");
            IList rows = (IList)GetMember(history, "Rows");
            if (rows == null)
                throw new InvalidOperationException("HistoryResult.Rows must be a mutable list for synthetic data.");
            rows.Clear();
            Type usageType = app.GetType("AiUsage.Usage", true);
            string[] models = new[] { "claude-sonnet-4", "gpt-5-codex", "gemini-2.5-pro", "deepseek-v3", "openrouter-synthetic" };
            for (int day = 0; day < 7; day++)
            {
                for (int providerIndex = 0; providerIndex < providerIds.Length; providerIndex++)
                {
                    object row = CreateInstance(usageType, new object[0]);
                    SetMember(row, "Id", providerIds[providerIndex]);
                    SetMember(row, "Model", models[providerIndex]);
                    SetMember(row, "Day", DateTime.Today.AddDays(-day));
                    SetMember(row, "Input", 1200L + providerIndex * 150L + day * 10L);
                    SetMember(row, "Output", 450L + providerIndex * 60L + day * 7L);
                    SetMember(row, "CacheRead", 80L + day * 2L);
                    SetMember(row, "CacheWrite", 24L + day);
                    SetMember(row, "Cost", 0.025 + providerIndex * 0.01 + day * 0.001);
                    rows.Add(row);
                }
            }

            IDictionary notes = (IDictionary)GetMember(history, "Notes");
            notes.Clear();
            foreach (string id in providerIds)
                notes[id] = "Synthetic smoke data";

            Type resultType = app.GetType("AiUsage.ProviderResult", true);
            Type meterType = app.GetType("AiUsage.Meter", true);
            IDictionary results = (IDictionary)GetMember(state, "Results");
            results.Clear();

            for (int index = 0; index < providerIds.Length; index++)
            {
                object result = CreateInstance(resultType, new object[0]);
                SetMember(result, "Id", providerIds[index]);
                SetMember(result, "Status", "Connected");
                SetMember(result, "Detail", "Synthetic smoke fixture");
                SetMember(result, "UpdatedUtc", DateTime.UtcNow.AddMinutes(-4));
                SetMember(result, "Success", true);

                IList meters = (IList)GetMember(result, "Meters");
                meters.Clear();
                object meter = CreateInstance(meterType, new object[0]);
                SetMember(meter, "Label", "Weekly");
                SetMember(meter, "Value", "42% used");
                SetMember(meter, "Remaining", 0.58);
                SetMember(meter, "ResetUtc", DateTime.UtcNow.AddDays(3));
                meters.Add(meter);
                results.Add(providerIds[index], result);
            }

            string[] enabledIds = GetMember(state, "EnabledIds") as string[];
            if (enabledIds == null || enabledIds.Length != providerIds.Length)
                throw new InvalidOperationException("Synthetic provider IDs were not applied through Preferences.EnabledIds.");
        }

        private static object GetMember(object instance, string name)
        {
            FieldInfo field = instance.GetType().GetField(name, InstanceFlags);
            if (field != null)
                return field.GetValue(instance);
            PropertyInfo property = instance.GetType().GetProperty(name, InstanceFlags);
            if (property != null)
                return property.GetValue(instance, null);
            throw new MissingMemberException(instance.GetType().FullName, name);
        }

        private static void SetMember(object instance, string name, object value)
        {
            FieldInfo field = instance.GetType().GetField(name, InstanceFlags);
            if (field != null)
            {
                field.SetValue(instance, value);
                return;
            }
            PropertyInfo property = instance.GetType().GetProperty(name, InstanceFlags);
            MethodInfo setter = property == null ? null : property.GetSetMethod(true);
            if (setter == null)
                throw new MissingMemberException(instance.GetType().FullName, name);
            setter.Invoke(instance, new[] { value });
        }

        private static void InvokeNoArguments(object instance, string methodName)
        {
            MethodInfo method = instance.GetType().GetMethod(methodName, InstanceFlags, null, Type.EmptyTypes, null);
            if (method == null)
                throw new MissingMethodException(instance.GetType().FullName, methodName + "()");
            method.Invoke(instance, null);
        }

        private static void InvokeWithArgument(object instance, string methodName, object argument)
        {
            MethodInfo method = instance.GetType().GetMethod(methodName, InstanceFlags, null,
                new[] { argument.GetType() }, null);
            if (method == null)
                throw new MissingMethodException(instance.GetType().FullName, methodName + "(" + argument.GetType().Name + ")");
            method.Invoke(instance, new[] { argument });
        }

        private static void AssertBoolean(object instance, string name, bool expected, string message)
        {
            object value = GetMember(instance, name);
            if (!(value is bool) || (bool)value != expected)
                throw new InvalidOperationException(message + " Expected " + name + "=" + expected + ", got " +
                    (value == null ? "null" : Convert.ToString(value, CultureInfo.InvariantCulture)) + ".");
        }

        private static RenderSample CaptureForm(Form form, string path, bool keepVisible)
        {
            if (form.WindowState == FormWindowState.Minimized)
                form.WindowState = FormWindowState.Normal;
            if (!form.Visible)
                form.Show();
            Application.DoEvents();
            form.Invalidate();
            form.Update();
            Application.DoEvents();

            Size size = form.Size;
            if (size.Width < 1 || size.Height < 1)
                throw new InvalidOperationException("Form has an empty client area: " + form.GetType().FullName);
            var bounds = new Rectangle(Point.Empty, size);
            var stopwatch = Stopwatch.StartNew();
            using (var bitmap = new Bitmap(size.Width, size.Height))
            {
                form.DrawToBitmap(bitmap, bounds);
                stopwatch.Stop();
                if (!string.IsNullOrEmpty(path))
                    bitmap.Save(path, ImageFormat.Png);
            }
            if (!keepVisible)
            {
                form.Hide();
                Application.DoEvents();
            }
            return new RenderSample { ElapsedMilliseconds = stopwatch.ElapsedMilliseconds, Size = size };
        }

        private static long CaptureAndDisposeForm(Form form, string path)
        {
            try
            {
                return CaptureForm(form, path, false).ElapsedMilliseconds;
            }
            finally
            {
                DisposeObject(form);
            }
        }

        private static long CaptureConnectionsForm(Type formType, string configDirectory, string path)
        {
            string previousClaudeConfig = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR", EnvironmentVariableTarget.Process);
            string previousLocalAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA", EnvironmentVariableTarget.Process);
            string previousOpenRouterKey = Environment.GetEnvironmentVariable("OPENROUTER_API_KEY", EnvironmentVariableTarget.Process);
            string previousDeepSeekKey = Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY", EnvironmentVariableTarget.Process);
            Form form = null;
            try
            {
                Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", configDirectory, EnvironmentVariableTarget.Process);
                Environment.SetEnvironmentVariable("LOCALAPPDATA", configDirectory, EnvironmentVariableTarget.Process);
                Environment.SetEnvironmentVariable("DEEPSEEK_API_KEY", null, EnvironmentVariableTarget.Process);
                Environment.SetEnvironmentVariable("OPENROUTER_API_KEY", null, EnvironmentVariableTarget.Process);
                form = (Form)CreateInstance(formType, new object[0]);
                return CaptureForm(form, path, false).ElapsedMilliseconds;
            }
            finally
            {
                try
                {
                    DisposeObject(form);
                }
                finally
                {
                    Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", previousClaudeConfig, EnvironmentVariableTarget.Process);
                    Environment.SetEnvironmentVariable("LOCALAPPDATA", previousLocalAppData, EnvironmentVariableTarget.Process);
                    Environment.SetEnvironmentVariable("DEEPSEEK_API_KEY", previousDeepSeekKey, EnvironmentVariableTarget.Process);
                    Environment.SetEnvironmentVariable("OPENROUTER_API_KEY", previousOpenRouterKey, EnvironmentVariableTarget.Process);
                }
            }
        }

        private static double MeasureIdleCpu(int seconds)
        {
            using (Process process = Process.GetCurrentProcess())
            {
                TimeSpan cpuBefore = process.TotalProcessorTime;
                var elapsed = Stopwatch.StartNew();
                while (elapsed.Elapsed.TotalSeconds < seconds)
                {
                    Application.DoEvents();
                    Thread.Sleep(40);
                }
                elapsed.Stop();
                TimeSpan cpuAfter = process.TotalProcessorTime;
                return Math.Max(0, (cpuAfter - cpuBefore).TotalMilliseconds / elapsed.Elapsed.TotalMilliseconds * 100.0);
            }
        }

        private static void RunDiagnose(string executablePath, int timeoutSeconds)
        {
            var output = new StringBuilder();
            var errorOutput = new StringBuilder();
            object outputLock = new object();
            var startInfo = new ProcessStartInfo
            {
                FileName = executablePath,
                Arguments = "--diagnose",
                WorkingDirectory = Path.GetDirectoryName(executablePath),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using (var process = new Process())
            {
                process.StartInfo = startInfo;
                process.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data != null) AppendLimited(output, outputLock, e.Data);
                };
                process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data != null) AppendLimited(errorOutput, outputLock, e.Data);
                };

                var stopwatch = Stopwatch.StartNew();
                if (!process.Start())
                    throw new InvalidOperationException("Could not launch AiUsage.exe --diagnose.");
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                if (!process.WaitForExit(timeoutSeconds * 1000))
                {
                    KillProcessTree(process);
                    throw new TimeoutException("AiUsage.exe --diagnose exceeded " + timeoutSeconds + " seconds.");
                }
                process.WaitForExit();
                stopwatch.Stop();
                process.Refresh();

                Console.WriteLine("--diagnose exit code: " + process.ExitCode + "; elapsed " +
                    stopwatch.ElapsedMilliseconds + " ms; peak working set " + FormatBytes(process.PeakWorkingSet64) +
                    "; private memory " + FormatBytes(process.PrivateMemorySize64));
                PrintChildOutput("--diagnose output", output, outputLock);
                PrintChildOutput("--diagnose errors", errorOutput, outputLock);
                if (process.ExitCode != 0)
                    throw new InvalidOperationException("AiUsage.exe --diagnose returned exit code " + process.ExitCode + ".");
            }
        }

        private static void AppendLimited(StringBuilder builder, object sync, string line)
        {
            lock (sync)
            {
                if (builder.Length >= 8000)
                    return;
                int remaining = 8000 - builder.Length;
                builder.AppendLine(line.Length > remaining ? line.Substring(0, remaining) : line);
            }
        }

        private static void PrintChildOutput(string title, StringBuilder builder, object sync)
        {
            lock (sync)
            {
                if (builder.Length > 0)
                {
                    Console.WriteLine(title + ":");
                    Console.WriteLine(builder.ToString().TrimEnd());
                }
            }
        }

        private static void KillProcessTree(Process process)
        {
            try
            {
                string taskkill = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "taskkill.exe");
                using (var killer = Process.Start(new ProcessStartInfo
                {
                    FileName = taskkill,
                    Arguments = "/PID " + process.Id.ToString(CultureInfo.InvariantCulture) + " /T /F",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                }))
                {
                    if (killer != null)
                        killer.WaitForExit(5000);
                }
            }
            catch
            {
                try { if (!process.HasExited) process.Kill(); }
                catch { }
            }
        }

        private static int GetGdiObjectCount()
        {
            using (Process process = Process.GetCurrentProcess())
                return GetGuiResources(process.Handle, 0);
        }

        private static void UpdateGdiPeak(ref int peak)
        {
            peak = Math.Max(peak, GetGdiObjectCount());
        }

        private static MemorySnapshot ReadMemory()
        {
            using (Process process = Process.GetCurrentProcess())
            {
                process.Refresh();
                return new MemorySnapshot
                {
                    WorkingSet = process.WorkingSet64,
                    PrivateBytes = process.PrivateMemorySize64
                };
            }
        }

        private static void PrintMemory(string label, MemorySnapshot snapshot)
        {
            if (snapshot == null)
                return;
            Console.WriteLine(label + " memory: working set " + FormatBytes(snapshot.WorkingSet) +
                ", private " + FormatBytes(snapshot.PrivateBytes));
        }

        private static string FormatBytes(long bytes)
        {
            return (bytes / 1024.0 / 1024.0).ToString("F1", CultureInfo.InvariantCulture) + " MiB";
        }

        private static string FormatSize(Size size)
        {
            return size.Width + "x" + size.Height;
        }

        private static string CreateTemporaryDirectory(string prefix)
        {
            string path = Path.Combine(Path.GetFullPath(Path.GetTempPath()), prefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        private static void DeleteTemporaryDirectory(string path)
        {
            if (!Directory.Exists(path))
                return;
            string tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string fullPath = Path.GetFullPath(path);
            string leaf = Path.GetFileName(fullPath);
            if (!fullPath.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase) ||
                !leaf.StartsWith("AiUsage-Smoke-Config-", StringComparison.Ordinal))
                throw new InvalidOperationException("Refusing to remove a path outside the harness-owned temp directory.");
            Directory.Delete(fullPath, true);
        }

        private static void DisposeObject(object value)
        {
            if (value == null)
                return;
            IDisposable disposable = value as IDisposable;
            if (disposable != null)
            {
                disposable.Dispose();
                return;
            }
            MethodInfo dispose = value.GetType().GetMethod("Dispose", InstanceFlags, null, Type.EmptyTypes, null);
            if (dispose != null)
                dispose.Invoke(value, null);
        }

        private static Exception Unwrap(Exception error)
        {
            while (error is TargetInvocationException && error.InnerException != null)
                error = error.InnerException;
            return error;
        }

        [DllImport("user32.dll")]
        private static extern int GetGuiResources(IntPtr process, uint flags);

        private sealed class Options
        {
            public string ExecutablePath;
            public string OutputPath;
            public int IdleSeconds;
            public int DiagnoseTimeoutSeconds;
            public bool Diagnose;
        }

        private sealed class RenderSample
        {
            public long ElapsedMilliseconds;
            public Size Size;
        }

        private sealed class WarmupSample
        {
            public long StartupMilliseconds;
            public MemorySnapshot StartupMemory;
            public int GdiPeak;
            public int GdiAfter;
        }

        private sealed class MemorySnapshot
        {
            public long WorkingSet;
            public long PrivateBytes;
        }
    }
}
