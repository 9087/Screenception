namespace Screenception.Desktop;

// Count completed taps, not key repeats. Message timestamps survive UI delays and wrap.
internal sealed class DoubleCtrl
{
    private int _down, _first;
    private uint _pressedAt, _releasedAt;

    internal void Reset() => _down = _first = 0;

    internal bool Feed(int side, bool down, uint time, bool modifier)
    {
        if (side == 0 || modifier) { Reset(); return false; }
        if (down)
        {
            if (_down == side) return false;
            if (_down != 0) { Reset(); return false; }
            _down = side;
            _pressedAt = time;
            return false;
        }
        if (_down != side || unchecked(time - _pressedAt) > 250) { Reset(); return false; }
        _down = 0;
        if (_first == side && unchecked(time - _releasedAt) <= 400)
        {
            Reset();
            return true;
        }
        _first = side;
        _releasedAt = time;
        return false;
    }
}
