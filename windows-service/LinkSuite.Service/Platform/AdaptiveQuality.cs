namespace LinkSuite.Service.Platform;

/// <summary>
/// Shared "raise quality when there's room, drop it the moment there isn't" controller for
/// ScreenShareSession and WebcamSession. Both used to encode at one fixed JPEG quality regardless of
/// whether the PC/network could actually keep up with the target frame rate - on a fast, idle machine
/// that leaves real quality on the table, and on a slow/busy one it can quietly fall behind the target
/// FPS with no attempt to recover. This reacts to the same per-frame timing both pumps already
/// compute (how much slack was left before the next frame was due), so protecting frame rate ("the
/// speed of the stream") always takes priority: a single frame running behind drops quality quickly,
/// while raising it only happens after a sustained comfortable streak, so a brief blip doesn't make
/// the picture visibly flicker between quality levels.
/// </summary>
internal sealed class AdaptiveQuality
{
    private readonly int _min;
    private readonly int _max;
    private int _current;
    private int _goodStreak;
    private int _badStreak;

    public AdaptiveQuality(int min, int max, int start)
    {
        _min = min;
        _max = max;
        _current = Math.Clamp(start, min, max);
    }

    public int Current => _current;

    /// <param name="slackMs">
    /// Positive: this frame finished this many ms before it was due (room to spare).
    /// Negative: this frame ran this many ms over its budget (falling behind).
    /// </param>
    public void Report(long slackMs)
    {
        if (slackMs < 0)
        {
            _goodStreak = 0;
            _badStreak++;
            // Two frames in a row running over budget is enough to act - waiting longer would mean
            // visibly stuttering video while this "waits to be sure".
            if (_badStreak >= 2)
            {
                _current = Math.Max(_min, _current - 5);
                _badStreak = 0;
            }
        }
        else
        {
            _badStreak = 0;
            _goodStreak++;
            // Only raise quality after a long comfortable streak (default call sites use ~Fps*1.5
            // frames, i.e. roughly 1.5 seconds of real headroom) - a single lucky fast frame isn't
            // evidence the PC can sustain more encode work every frame.
            if (_goodStreak >= 15)
            {
                _current = Math.Min(_max, _current + 1);
                _goodStreak = 0;
            }
        }
    }
}
