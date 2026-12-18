using System;
using System.Collections.Generic;
using System.Linq;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// One replay of a kingdom's trouble (bases §8, "one timeline"), moved on a piece at a time so that what a guarding company does
    /// between two arrivals counts for the next one. Strictly in order of time: of arrivals due at the same moment the one that has waited
    /// longest comes first, then the lower region id. Moving on in any number of pieces gives what moving on at once gives.
    /// <see cref="TroubleRules.Settle"/> is this, run to its end.
    /// </summary>
    public sealed class TroubleTimeline
    {
        private readonly string _realmId;
        private readonly List<TendedRegion> _live = new List<TendedRegion>();
        private readonly List<long> _arrivals;
        private readonly TroubleRules.Online _online;
        private readonly int _capOnline, _capAway;
        private long _at = long.MinValue;

        /// <summary>
        /// Takes the kingdom as it was left. Land no longer tended, or tended anew since, is reset; nothing is replayed from more than
        /// <see cref="TroubleRules.MostReplayed"/> before <paramref name="now"/>, the real one, however the replay is cut.
        /// </summary>
        public TroubleTimeline(string realmId, IEnumerable<TendedRegion> regions, List<long> kingdomArrivals, DateTime onlineFrom,
            DateTime onlineUntil, DateTime now, int capOnline = TroubleRules.KingdomPerHour, int capAway = TroubleRules.KingdomPerHourAway)
        {
            _realmId = realmId;
            _arrivals = kingdomArrivals;
            _online = new TroubleRules.Online(onlineFrom, onlineUntil);
            _capOnline = Math.Max(1, capOnline);
            _capAway = Math.Max(1, capAway);

            long floor = (now - TroubleRules.MostReplayed).Ticks;
            foreach (var r in regions.OrderBy(r => r.Region.RegionId, StringComparer.Ordinal))
            {
                var s = r.State;
                if (!TroubleRules.IsTended(r.Region, r.Layout)) { TroubleRules.Reset(s, now); continue; }
                long since = TroubleRules.TendedSinceTicks(r.Region);
                // The land became this holder's, or clear, after it was last settled: what stood before is gone.
                if (since > s.SettledToUtcTicks) TroubleRules.Reset(s, new DateTime(Math.Min(since, now.Ticks), DateTimeKind.Utc));
                if (s.SettledToUtcTicks < floor) s.SettledToUtcTicks = floor;
                if (s.SettledToUtcTicks > now.Ticks) s.SettledToUtcTicks = now.Ticks;
                _live.Add(r);
            }
        }

        /// <summary>
        /// Moves on to the first trouble that comes at or before <paramref name="until"/> and returns it, or to
        /// <paramref name="until"/> and returns null. Between calls a trouble may be cleared, as of the moment reached.
        /// </summary>
        public (TendedRegion Region, TroubleStanding Trouble, DateTime At)? Advance(DateTime until)
        {
            var waiting = new HashSet<TendedRegion>();
            while (true)
            {
                TendedRegion next = null;
                long nextAt = long.MaxValue, nextSince = long.MaxValue;
                foreach (var r in _live)
                {
                    if (waiting.Contains(r)) continue;
                    long since = DueSince(r.State);
                    if (since > until.Ticks) continue;
                    long at = RoomAt(Math.Max(since, Math.Max(_at, r.State.SettledToUtcTicks)));
                    // Ties by when it fell due, then by region id (the list is in that order).
                    if (next != null && (at > nextAt || (at == nextAt && since >= nextSince))) continue;
                    next = r; nextAt = at; nextSince = since;
                }
                if (next == null || nextAt > until.Ticks) break;

                var came = new DateTime(nextAt, DateTimeKind.Utc);
                _at = nextAt;
                var trouble = TroubleRules.Roll(_realmId, next, came);
                if (trouble == null)
                {
                    // The region is full, or no place is free: it waits, due, until one is.
                    waiting.Add(next);
                    continue;
                }
                next.State.Troubles.Add(trouble);
                next.State.Arrivals++;
                next.State.Progress = 0;
                next.State.DueSinceUtcTicks = 0;
                next.State.SettledToUtcTicks = nextAt;
                _arrivals.RemoveAll(t => t <= nextAt - TroubleRules.CapWindow.Ticks);
                _arrivals.Add(nextAt);
                return (next, trouble, came);
            }

            foreach (var s in _live.Select(r => r.State).Where(s => s.SettledToUtcTicks < until.Ticks))
            {
                long since = DueSince(s);
                if (since <= until.Ticks)
                {
                    s.Progress = 1;
                    s.DueSinceUtcTicks = since;
                }
                else
                {
                    s.Progress = Math.Min(1, s.Progress + TroubleRules.Gained(new DateTime(s.SettledToUtcTicks, DateTimeKind.Utc), until, _online));
                }
                s.SettledToUtcTicks = until.Ticks;
            }
            _at = Math.Max(_at, until.Ticks);
            return null;
        }

        /// <summary>When a region's next trouble fell due, or falls due.</summary>
        private long DueSince(TendingState state) =>
            state.DueSinceUtcTicks != 0 ? state.DueSinceUtcTicks : TroubleRules.DueAt(state, _online);

        /// <summary>The first moment from <paramref name="at"/> on that the kingdom's hour has room.</summary>
        private long RoomAt(long at)
        {
            while (true)
            {
                var inHour = _arrivals.Where(t => t <= at && t > at - TroubleRules.CapWindow.Ticks).ToList();
                if (inHour.Count < (_online.Contains(new DateTime(at, DateTimeKind.Utc)) ? _capOnline : _capAway)) return at;
                long free = inHour.Min() + TroubleRules.CapWindow.Ticks;
                // Coming back online can make room sooner, as more may come then.
                at = _online.From.Ticks > at && _online.From.Ticks < free ? _online.From.Ticks : free;
            }
        }
    }
}
