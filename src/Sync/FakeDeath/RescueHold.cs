using System.Diagnostics;
using SeamlessCoop.Core.Constants;

namespace SeamlessCoop;

internal struct RescueHold
{
    private long _start;
    internal int Target { get; private set; }
    internal bool Pending { get; private set; }
    internal double Progress { get; private set; }

    // Only crossing the threshold emits a request. Network latency must not
    // change the prompt, even if the player releases the key after filling it.
    internal bool Advance(int target, bool held, bool hasFlask, long now)
    {
        if (Pending) return false;
        if (target <= 0 || !held || !hasFlask)
        {
            this = default;
            return false;
        }
        if (Target != target)
        {
            Target = target;
            _start = now;
        }
        Progress = Math.Clamp(Stopwatch.GetElapsedTime(_start, now).TotalSeconds / GameConstants.ReviveHoldSeconds, 0, 1);
        if (Progress < 1) return false;
        Pending = true;
        _start = now;
        return true;
    }

    internal bool Expire(long now)
    {
        if (!Pending || Stopwatch.GetElapsedTime(_start, now).TotalSeconds < GameConstants.ReviveAttemptCooldownSeconds)
            return false;
        this = default;
        return true;
    }

    // Every contender clears the prompt. Exactly one receives the charge cost.
    internal bool Complete(int target, int revivedBy, int localId)
    {
        if (!Pending || target != Target) return false;
        this = default;
        return revivedBy == localId && localId > 0;
    }
}
