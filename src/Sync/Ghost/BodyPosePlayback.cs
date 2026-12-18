using System.Diagnostics;

namespace SeamlessCoop.Ghost.GhostBase;

internal struct BodyPosePlayback
{
    private long _played;
    private long _lastParry;

    internal bool TryBegin(in NetNode.RemoteSnapshot pose, long now)
    {
        if (pose.AnimRevision == _played) return false;
        // Spread a short burst of retried parries across visible frames.
        // A different pose supersedes the burst immediately. A freshly
        // created avatar should only play the most recent pose.
        bool parry = pose.Anim?.StartsWith("blockEnd", StringComparison.OrdinalIgnoreCase) == true &&
                     RemoteWeaponReplay.IsShieldPose(pose.Anim);
        if (parry && pose.ConsecutiveAnims > 1 && _played > 0 && pose.AnimRevision > _played)
        {
            if (_lastParry > 0 && Stopwatch.GetElapsedTime(_lastParry, now).TotalMilliseconds < 70)
                return false;
            _played = Math.Max(_played + 1, pose.AnimRevision - pose.ConsecutiveAnims + 1);
        }
        else
            _played = pose.AnimRevision;
        _lastParry = parry ? now : 0;
        return true;
    }
}
