using AIStartupSimulator.DataCenter.World;
using UnityEngine;

namespace AissMultiplayer.World;

/// <summary>
/// Shows the host's clock on a client. The fields are written directly because SetTime and
/// UpdateTime raise day/hour events that would run day-rollover simulation a second time.
/// </summary>
internal sealed class ClockMirror
{
    private int _day = 1;
    private float _hour = 8f;
    private float _hoursPerSecond;
    private bool _hasSample;

    public void Receive(int day, float hour, float hoursPerSecond)
    {
        _day = Mathf.Max(1, day);
        _hour = Mathf.Repeat(hour, 24f);
        _hoursPerSecond = Mathf.Max(0f, hoursPerSecond);
        _hasSample = true;
        Write();
    }

    public void Tick(float deltaTime)
    {
        if (!_hasSample)
        {
            return;
        }

        _hour += _hoursPerSecond * deltaTime;
        if (_hour >= 24f)
        {
            _hour -= 24f;
            _day++;
        }

        Write();
    }

    private void Write()
    {
        var clock = GameTimeManager.Instance;
        if (clock == null)
        {
            return;
        }

        clock.currentDay = _day;
        clock.currentHour = _hour;
        clock.hasExplicitTime = true;
        clock.lastHour = Mathf.FloorToInt(_hour);
        clock.lastMinute = Mathf.FloorToInt(_hour * 60f % 60f);
    }

    /// <summary>The host's working-day state: bit 0 day end reached, bit 1 day ending, bit 2 settlement open; plus the workday number.</summary>
    public static (byte Phase, int Workday) SampleDay()
    {
        var loop = GameLoopManager.Instance;
        if (loop == null)
        {
            return (0, 0);
        }

        var phase = (loop.dayEndReached ? 1 : 0) | (loop.isEndingDay ? 2 : 0) | (loop.settlementController != null ? 4 : 0);
        return ((byte)phase, loop.workdayDay);
    }

    /// <summary>
    /// A guest's day loop is frozen; writing the host's state into it keeps the open sign, the day-end hint
    /// and everything else that asks "can the shop open now?" in step with the host.
    /// </summary>
    public static void ApplyDay(byte phase, int workday)
    {
        var loop = GameLoopManager.Instance;
        if (loop == null)
        {
            return;
        }

        loop.dayEndReached = (phase & 1) != 0;
        loop.isEndingDay = (phase & 2) != 0;
        loop.workdayDay = workday;
        HostPhase = phase;
    }

    /// <summary>Last day phase received from the host (guest).</summary>
    public static byte HostPhase { get; private set; }

    public static (int Day, float Hour, float HoursPerSecond) SampleHost()
    {
        var clock = GameTimeManager.Instance;
        if (clock == null)
        {
            return (1, 8f, 0f);
        }

        var paused = clock.IsClockPaused || Time.timeScale <= 0f;
        var rate = paused ? 0f : clock.TimeScale * Time.timeScale / 3600f;
        if (clock.IsFastForwarding)
        {
            rate = clock.fastForwardRate / 3600f;
        }

        return (clock.CurrentDay, clock.CurrentHour, rate);
    }
}
