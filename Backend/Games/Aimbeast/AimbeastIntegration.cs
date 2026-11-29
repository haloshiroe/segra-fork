using Serilog;
using System.Diagnostics;
using ObsKit.NET.Sources;
using System.Runtime.InteropServices;
using Segra.Backend.Core.Models;

namespace Segra.Backend.Games.Aimbeast
{
    /// <summary>
    /// Marks every scenario run in the recording as a section titled with the scenario.
    /// <list type="bullet">
    /// <item>A run starts when the scenario HUD shows and the "Press F to start" prompt does not, so runs started from
    /// the buttons of the end screen count too.</item>
    /// <item>The scenario reset key ends the run and starts the next one, for restarts partway through, which look no
    /// different on screen.</item>
    /// <item>It ends when the "FINAL SCORE" screen is read, or when the HUD is gone, e.g. after leaving to the menu.</item>
    /// <item>The title is the scenario name at the bottom center of the HUD, read with OCR.</item>
    /// </list>
    /// The prompt and the end screen need the game in English.
    /// </summary>
    internal class AimbeastIntegration : OcrIntegration
    {
        // Shorter ones are the HUD flashing by, or a scenario that was left right away
        private static readonly TimeSpan MinRun = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan HudGone = TimeSpan.FromSeconds(5);
        private static readonly CropRegion FinalScore = new(0.4, 0.17, 0.2, 0.16);
        private static readonly CropRegion StartPrompt = new(0.35, 0.45, 0.3, 0.1);

        private readonly object _lock = new();
        private readonly List<string> _names = [];
        private Recording? _recording;
        private DateTime _startedAt;
        private DateTime _nameSeenAt;
        // The scenario name on screen right now, null while there is none
        private string? _name;

        protected override OcrConfig GetConfig() => new()
        {
            LogPrefix = "Aimbeast",
            CropRegion = new CropRegion(0.3, 0.962, 0.4, 0.038),
            Keywords = [],
            // White HUD text over a light sky or floor
            Threshold = 215,
            ReferenceHeight = 1440,
            PollIntervalMs = 500,
        };

        public override void OnResetHotkey()
        {
            // The key is global, only presses in the game count
            if (!IsGameFocused())
            {
                Log.Debug("[Aimbeast] Reset key ignored, the game is not focused");
                return;
            }

            Log.Information("[Aimbeast] Reset key pressed");
            lock (_lock)
            {
                var now = DateTime.Now;
                Finish(now);
                Begin(now);
            }
        }

        public override async Task Shutdown()
        {
            lock (_lock)
                Finish(_nameSeenAt);

            await base.Shutdown();
        }

        protected override void ProcessText(string text) => ReadName(text, DateTime.Now);

        private void ReadName(string text, DateTime now)
        {
            // The HUD font has capitals only, so a lowercase L is a misread I
            var name = string.Join(' ', text.Replace('l', 'I').Replace('•', '-').ToUpperInvariant()
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

            lock (_lock)
            {
                _name = name.Count(char.IsLetter) >= 4 ? name : null;
                if (_recording == null || _name == null)
                    return;

                _names.Add(_name);
                _nameSeenAt = now;
            }
        }

        protected override Task OnPoll(GameCapture source) => Advance(DateTime.Now, async (region, threshold, height) =>
            (await Recognize(source, region, threshold, referenceHeight: height).ConfigureAwait(false))?.Text);

        // Starts and ends runs on what the last name read and, where needed, one more region show
        private async Task Advance(DateTime now, Func<CropRegion, int, int, Task<string?>> read)
        {
            bool running, nameVisible;
            lock (_lock)
            {
                running = _recording != null;
                nameVisible = _name != null;
            }

            if (running && !nameVisible)
            {
                // The end screen replaces the HUD, so it is only looked for while the name is gone
                var text = await read(FinalScore, 200, 480).ConfigureAwait(false);
                lock (_lock)
                {
                    if (text != null && FuzzyContains(text, "FINAL SCORE"))
                        Finish(now);
                    else if (now - _nameSeenAt > HudGone)
                        Finish(_nameSeenAt);
                }
            }
            else if (!running && nameVisible)
            {
                // Waiting at the prompt is not part of the run
                var text = await read(StartPrompt, 215, 720).ConfigureAwait(false);
                if (text != null && FuzzyContains(text, "TO START"))
                    return;

                lock (_lock)
                {
                    if (_recording == null && _name != null)
                        Begin(now);
                }
            }
        }

        // Callers hold _lock
        private void Begin(DateTime now)
        {
            _recording = AppState.Instance.Recording;
            _startedAt = now;
            _nameSeenAt = now;
            _names.Clear();
            if (_name != null)
                _names.Add(_name);
        }

        // Callers hold _lock
        private void Finish(DateTime end)
        {
            var recording = _recording;
            _recording = null;
            if (recording == null)
                return;

            // The most common read is the right one, single frames get a letter wrong
            var title = _names.GroupBy(n => n).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key;
            _names.Clear();

            // No name means the key was pressed outside a scenario
            if (title == null || end - _startedAt < MinRun)
            {
                Log.Information($"[Aimbeast] Dropped a run of {(end - _startedAt).TotalSeconds:0} s of {title ?? "an unread scenario"}");
                return;
            }

            var match = new GameMatch
            {
                StartTime = _startedAt - recording.StartTime,
                EndTime = end - recording.StartTime,
                Title = title,
            };
            recording.AddMatch(match);
            Log.Information($"[Aimbeast] {title} from {match.StartTime} to {match.EndTime}");
        }

        private bool IsGameFocused()
        {
            _ = GetWindowThreadProcessId(GetForegroundWindow(), out uint processId);
            try
            {
                using var process = Process.GetProcessById((int)processId);
                return process.ProcessName.StartsWith("Aimbeast", StringComparison.OrdinalIgnoreCase);
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    }
}
