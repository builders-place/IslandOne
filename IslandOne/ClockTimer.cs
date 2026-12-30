namespace IslandOne;

public enum ClockMode { Countdown, Stopwatch }

/// <summary>A countdown timer and a stopwatch in one small engine. Call <see cref="Update"/> on a UI tick.</summary>
public sealed class ClockTimer
{
    private TimeSpan _accumulated;
    private DateTime _startedAt;

    /// <summary>Raised from <see cref="Update"/> when a countdown reaches zero.</summary>
    public event Action? Completed;

    public ClockMode Mode { get; private set; } = ClockMode.Countdown;
    public TimeSpan Length { get; private set; } = TimeSpan.FromMinutes(5);
    public bool Running { get; private set; }
    public bool IsFinished { get; private set; }
    public DateTime FinishedAt { get; private set; }

    public TimeSpan Elapsed => Running ? _accumulated + (DateTime.UtcNow - _startedAt) : _accumulated;

    /// <summary>What the clock should show: time left for a countdown, time passed for a stopwatch.</summary>
    public TimeSpan Display
    {
        get
        {
            if (Mode == ClockMode.Stopwatch) return Elapsed;
            double left = Math.Max(0, (Length - Elapsed).TotalSeconds);
            return TimeSpan.FromSeconds(Math.Ceiling(left)); // 05:00 stays 05:00 until a full second passed
        }
    }

    /// <summary>True while something is worth showing on the island (running, paused part-way, or finished).</summary>
    public bool HasActivity => Running || IsFinished || _accumulated > TimeSpan.Zero;

    public void SetMode(ClockMode mode)
    {
        if (Mode == mode) return;
        Mode = mode;
        Reset();
    }

    public void SetLength(TimeSpan length)
    {
        Length = length;
        Reset();
    }

    public void Start()
    {
        if (Running || IsFinished) return;
        _startedAt = DateTime.UtcNow;
        Running = true;
    }

    public void Pause()
    {
        if (!Running) return;
        _accumulated += DateTime.UtcNow - _startedAt;
        Running = false;
    }

    public void StartPause()
    {
        if (IsFinished) { Reset(); return; }
        if (Running) Pause(); else Start();
    }

    public void Reset()
    {
        Running = false;
        IsFinished = false;
        _accumulated = TimeSpan.Zero;
    }

    public void Update()
    {
        if (Running && Mode == ClockMode.Countdown && Elapsed >= Length)
        {
            _accumulated = Length;
            Running = false;
            IsFinished = true;
            FinishedAt = DateTime.UtcNow;
            Completed?.Invoke();
            return;
        }

        // a finished timer clears itself after a minute so it does not sit on the island forever
        if (IsFinished && DateTime.UtcNow - FinishedAt > TimeSpan.FromMinutes(1))
            Reset();
    }
}
