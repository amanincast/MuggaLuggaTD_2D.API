using System;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// A fight a holder fights once at their own walls, against a horde (<see cref="UprisingRules"/>) or a faction's army
    /// (<see cref="FactionSiegeRules"/>): how it stands at a moment. While it is held nothing is settled there; one left without a word is lost.
    /// </summary>
    public readonly struct WallsFight
    {
        /// <summary>How long a begun fight holds whoever came, once.</summary>
        public static readonly TimeSpan Hold = GuardRules.PlayerHolds;

        /// <summary>A begin sent again this soon is the same one (its answer was lost, the fight failed to load). Later it would be a second try.</summary>
        public static readonly TimeSpan SameBegin = TimeSpan.FromSeconds(60);

        /// <summary>How long after the hold the game still has to say that the fight was fought to its end.</summary>
        public static readonly TimeSpan WordWithin = TimeSpan.FromMinutes(3);

        /// <summary>The game ends a fight a little before the server's hold does, so that a win still gets there; more for a slow begin or a clock that is off.</summary>
        public static readonly TimeSpan LastMoments = TimeSpan.FromMinutes(3);

        private readonly long _heldUntil;
        private readonly bool _foughtOut;

        /// <param name="heldUntilUtcTicks">When its hold ends; 0 when it was never begun.</param>
        /// <param name="foughtOut">Whether it is known to have been neither won nor lost.</param>
        public WallsFight(long heldUntilUtcTicks, bool foughtOut)
        {
            _heldUntil = heldUntilUtcTicks;
            _foughtOut = foughtOut;
        }

        public bool WasBegun => _heldUntil > 0;

        /// <summary>Whether it is being fought then.</summary>
        public bool IsHeld(DateTime at) => at.Ticks < _heldUntil;

        /// <summary>The hold is over and nobody has said yet how the fight ended: nothing is settled there until <see cref="WordWithin"/> is up.</summary>
        public bool AwaitsWord(DateTime at) => Unsaid(at) && at.Ticks < _heldUntil + WordWithin.Ticks;

        /// <summary>It was left without a word (Mike, 2026-12-19: that is a loss).</summary>
        public bool WasLeft(DateTime at) => Unsaid(at) && at.Ticks >= _heldUntil + WordWithin.Ticks;

        /// <summary>Whether a begin at this moment is the first one sent again.</summary>
        public bool JustBegun(DateTime at) => IsHeld(at) && at.Ticks < _heldUntil - Hold.Ticks + SameBegin.Ticks;

        /// <summary>
        /// Whether the holder's game may be believed that the fight was neither won nor lost: near the end of the hold, or after it, its time was
        /// up; just after the begin it never loaded. In between it was left, whatever is said.
        /// </summary>
        public bool CanHaveRunOut(DateTime at)
        {
            if (!WasBegun || _foughtOut || at.Ticks >= _heldUntil + WordWithin.Ticks) return false;
            return at.Ticks >= _heldUntil - LastMoments.Ticks || JustBegun(at);
        }

        private bool Unsaid(DateTime at) => WasBegun && !_foughtOut && !IsHeld(at);
    }
}
