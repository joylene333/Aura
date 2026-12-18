namespace FlowDesk.Agent.Tools;

/// <summary>
/// A tiny grey picture of the screen, to tell whether an action changed anything. Each cell is the average
/// brightness of its part of the screen, so a blinking text cursor, a clock or a small hover effect barely
/// moves it, while a dialog, a selection or typed text changes many cells.
/// </summary>
internal sealed class ScreenFingerprint
{
    public const int Columns = 64, Rows = 40;

    /// <summary>A cell counts as changed when its brightness moves by more than this (0 to 255).</summary>
    public const int CellThreshold = 16;

    /// <summary>The screen counts as unchanged when no more than this many cells changed.</summary>
    public const int AllowedChangedCells = 2;

    private readonly byte[] _cells;

    private ScreenFingerprint(byte[] cells) => _cells = cells;

    public static ScreenFingerprint Of(RawScreenshot shot)
    {
        var (width, height) = (Math.Max(1, shot.Size.Width), Math.Max(1, shot.Size.Height));
        var pixels = shot.Bgra;
        var cells = new byte[Columns * Rows];
        for (var row = 0; row < Rows; row++)
        {
            int top = row * height / Rows, bottom = Math.Max(top + 1, (row + 1) * height / Rows);
            var stepY = Math.Max(1, (bottom - top) / 8);
            for (var column = 0; column < Columns; column++)
            {
                int left = column * width / Columns, right = Math.Max(left + 1, (column + 1) * width / Columns);
                var stepX = Math.Max(1, (right - left) / 8);
                long sum = 0, count = 0;
                for (var y = top; y < bottom && y < height; y += stepY)
                for (var x = left; x < right && x < width; x += stepX)
                {
                    var at = (y * width + x) * 4;
                    if (at + 2 >= pixels.Length) continue;
                    // BGRA: brightness as the eye sees it.
                    sum += (pixels[at + 2] * 77 + pixels[at + 1] * 150 + pixels[at] * 29) >> 8;
                    count++;
                }
                cells[row * Columns + column] = (byte)(count == 0 ? 0 : sum / count);
            }
        }
        return new ScreenFingerprint(cells);
    }

    /// <summary>How many cells differ noticeably between the two pictures.</summary>
    public int ChangedCells(ScreenFingerprint other)
    {
        var changed = 0;
        for (var i = 0; i < _cells.Length; i++)
            if (Math.Abs(_cells[i] - other._cells[i]) > CellThreshold) changed++;
        return changed;
    }

    public bool LooksLike(ScreenFingerprint other) => ChangedCells(other) <= AllowedChangedCells;
}

/// <summary>What an action did, to recognise the same action again: the tool, its details, and where (screenshot pixels).</summary>
internal sealed record ActionKey(string Tool, string Detail, int? X = null, int? Y = null)
{
    /// <summary>Points this close (screenshot pixels) are the same place: a model aiming again rarely hits the same pixel.</summary>
    public const int SamePlace = 8;

    public bool SameAs(ActionKey other) =>
        Tool == other.Tool && Detail == other.Detail &&
        (X is null) == (other.X is null) && (Y is null) == (other.Y is null) &&
        (X is null || Math.Abs(X.Value - other.X!.Value) <= SamePlace) &&
        (Y is null || Math.Abs(Y.Value - other.Y!.Value) <= SamePlace);
}

/// <summary>
/// Notices when FlowDesk is going round in circles: actions that change nothing on the screen. The agent tells it
/// what the screen looks like after each step (<see cref="Observed"/>); the tools tell it what they did or refused.
/// <list type="bullet">
/// <item>The same action again, right after it changed nothing, is refused with a hint to try something else
/// (<see cref="Repeats"/>).</item>
/// <item>After <see cref="ComputerUseOptions.StuckAfterUnchangedSteps"/> steps in a row whose actions changed nothing,
/// FlowDesk is stuck (<see cref="IsStuck"/>): the agent asks the person, or stops.</item>
/// </list>
/// Waiting, zooming, planning, questions and moving the mouse are neither progress nor its lack: a step with only
/// those leaves the count as it is, unless the screen changed (something finished loading), which resets it.
/// </summary>
internal sealed class ProgressWatch(ComputerUseOptions options)
{
    private ScreenFingerprint? _screen;
    private string? _focus;
    private readonly List<string> _attempts = [];   // performed or refused since the latest screenshot
    private ActionKey? _performed;                  // performed since the latest screenshot
    private ActionKey? _last;                       // the latest action performed
    private string? _lastDescription;
    private bool _lastChangedNothing;
    private readonly List<string> _unchanged = [];  // the attempts of the current run of steps that changed nothing

    /// <summary>Steps in a row whose actions changed nothing on the screen.</summary>
    public int UnchangedSteps { get; private set; }

    public bool IsStuck => options.StuckAfterUnchangedSteps > 0 && UnchangedSteps >= options.StuckAfterUnchangedSteps;

    /// <summary>The action of the latest step, when it changed nothing on the screen (else null): the model is told at once.</summary>
    public ActionKey? NoEffect { get; private set; }

    /// <summary>How <see cref="NoEffect"/> was described ("Pressed up").</summary>
    public string? NoEffectDescription { get; private set; }

    /// <summary>
    /// Why this action should not be done, or null to do it: the same action was just done and changed nothing.
    /// </summary>
    public string? Repeats(ActionKey action)
    {
        if (!options.RepeatCheck || !_lastChangedNothing || _last is not { } last || !last.SameAs(action)) return null;
        var what = _lastDescription is { Length: > 0 } d ? char.ToLowerInvariant(d[0]) + d[1..] : "did this";
        return $"Nothing was done: you already {what}, and the screen did not change, so doing it again won't help. " +
               "Try something different: if the cell, field or item is already selected, type the value or press a key; " +
               "zoom in to check what is there; or use another control or place. A new screenshot follows.";
    }

    public void Performed(ActionKey action, string description)
    {
        _performed = action;
        _lastDescription = description;
        _attempts.Add(description);
    }

    public void Refused(string tool) => _attempts.Add($"{tool} (refused)");

    /// <summary>The screen after a step, and the focused field as the model is told it.</summary>
    public void Observed(RawScreenshot shot, string? focus)
    {
        var now = ScreenFingerprint.Of(shot);
        var changed = _screen is null || !now.LooksLike(_screen) || focus != _focus;
        if (_attempts.Count > 0)
        {
            if (changed)
            {
                UnchangedSteps = 0;
                _unchanged.Clear();
            }
            else
            {
                UnchangedSteps++;
                _unchanged.AddRange(_attempts);
            }
            if (_performed is { } performed)
            {
                _last = performed;
                _lastChangedNothing = !changed;
                NoEffect = changed ? null : performed;
                NoEffectDescription = changed ? null : _lastDescription;
            }
            else
            {
                NoEffect = null;
                NoEffectDescription = null;
                if (changed) _lastChangedNothing = false;
            }
        }
        else
        {
            NoEffect = null;
            NoEffectDescription = null;
            if (changed)
            {
                UnchangedSteps = 0;
                _unchanged.Clear();
                _lastChangedNothing = false;
            }
        }
        _attempts.Clear();
        _performed = null;
        _screen = now;
        _focus = focus;
    }

    /// <summary>A person gave guidance: start counting again.</summary>
    public void Reset()
    {
        UnchangedSteps = 0;
        _unchanged.Clear();
        _lastChangedNothing = false;
    }

    /// <summary>The actions of the current run that changed nothing, the same ones counted: "Clicked left at (325, 633) ×4, Pressed enter ×2".</summary>
    public string Summary() => string.Join(", ", _unchanged
        .GroupBy(a => a)
        .Select(g => g.Count() > 1 ? $"{g.Key} ×{g.Count()}" : g.Key));

    /// <summary>The number of actions in the current run that changed nothing.</summary>
    public int UnchangedActions => _unchanged.Count;
}
