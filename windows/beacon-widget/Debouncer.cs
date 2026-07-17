namespace Beacon;

// Minimum-hold / debounce for a single lamp's rendered effect: a raw value
// only becomes "Committed" (what's actually drawn) once it has been the
// latest observed raw value continuously for at least `hold`. Prevents a
// rapid raw flip-flop (e.g. two poll ticks racing a hook write) from
// visibly flickering the lamp.
public sealed class Debouncer<T> where T : notnull
{
    private T _pending;
    private DateTimeOffset _pendingSince;

    // Settable (not readonly) so "Reload config" can pick up a new
    // debounce_ms without restarting the widget.
    public TimeSpan Hold { get; set; }

    public T Committed { get; private set; }

    public Debouncer(T initial, TimeSpan hold)
    {
        _pending = initial;
        Committed = initial;
        Hold = hold;
        _pendingSince = DateTimeOffset.MinValue;
    }

    public T Update(T raw, DateTimeOffset now)
    {
        if (!EqualityComparer<T>.Default.Equals(raw, _pending))
        {
            _pending = raw;
            _pendingSince = now;
        }
        if (now - _pendingSince >= Hold)
        {
            Committed = _pending;
        }
        return Committed;
    }
}
