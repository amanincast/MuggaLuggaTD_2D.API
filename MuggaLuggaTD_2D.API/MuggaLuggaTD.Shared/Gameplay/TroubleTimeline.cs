using System;
using System.Collections.Generic;
using System.Linq;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// One replay of a kingdom's trouble (bases §8, "one timeline"), moved on a piece at a time so that what a guarding company does
    /// between two arrivals counts for the next one. Strictly in order of time. At one moment, a guard's fight ends first (its caller moves
    /// on with <c>upTo</c>), then what has got to the walls is judged, then new trouble comes: of arrivals due at the same moment the one that
    /// has waited longest comes first, then the lower region id. Moving on in any number of pieces gives what moving on at once gives.
    /// <see cref="TroubleRules.Settle"/> is this, run to its end.
    /// </summary>
    public sealed class TroubleTimeline
    {
        private readonly string _realmId;
        private readonly List<TendedRegion> _live = new List<TendedRegion>();
        private readonly List<long> _arrivals;
        private readonly List<long> _broken;
        private readonly IReadOnlyCollection<WorldRegionData> _kingdom;
        private readonly TroubleRules.Online _online;
        private readonly int _capOnline, _capAway;
        private long _at = long.MinValue;

        /// <summary>
        /// Takes the kingdom as it was left. Land no longer tended, or tended anew since, is reset; nothing is replayed from more than
        /// <see cref="TroubleRules.MostReplayed"/> before <paramref name="now"/>, the real one, however the replay is cut.
        /// </summary>
        /// <param name="brokenAway">When pieces broke while the owner was away, for <see cref="TroubleStrikes.MostBroken"/>; updated.</param>
        /// <param name="kingdom">The owner's regions, the very ones in <paramref name="regions"/> among them: a study broken in one is gone for all.</param>
        public TroubleTimeline(string realmId, IEnumerable<TendedRegion> regions, List<long> kingdomArrivals, DateTime onlineFrom,
            DateTime onlineUntil, DateTime now, int capOnline = TroubleRules.KingdomPerHour, int capAway = TroubleRules.KingdomPerHourAway,
            List<long> brokenAway = null, IEnumerable<WorldRegionData> kingdom = null)
        {
            _broken = brokenAway ?? new List<long>();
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
                foreach (var t in s.Troubles.Where(t => !t.Judged && t.Target == TroubleTarget.None))
                    TroubleStrikes.Aim(_realmId, r, t, new DateTime(s.SettledToUtcTicks, DateTimeKind.Utc));
            }
            _kingdom = (kingdom ?? _live.Select(r => r.Region)).ToList();
        }

        /// <summary>
        /// Moves on to the first trouble that comes or gets to the walls at or before <paramref name="until"/> and returns it, already
        /// carried out, or to <paramref name="until"/> and returns null. Between calls a trouble may be cleared or held, as of the moment reached.
        /// </summary>
        /// <param name="upTo">Leaves what happens at <paramref name="until"/> itself for the next call: something of the caller's comes first.</param>
        public TroubleEvent Advance(DateTime until, bool upTo = false)
        {
            long last = upTo ? until.Ticks - 1 : until.Ticks;
            var waiting = new HashSet<TendedRegion>();
            while (true)
            {
                TendedRegion struck = null;
                TroubleStanding striker = null;
                foreach (var r in _live)
                    foreach (var t in r.State.Troubles)
                        if (!t.Judged && t.SettlesAtUtcTicks <= last && (striker == null || t.SettlesAtUtcTicks < striker.SettlesAtUtcTicks))
                            (struck, striker) = (r, t);

                TendedRegion next = null;
                long nextAt = long.MaxValue, nextSince = long.MaxValue;
                foreach (var r in _live)
                {
                    if (waiting.Contains(r)) continue;
                    long since = DueSince(r.State);
                    if (since > last) continue;
                    long from = Math.Max(since, Math.Max(_at, r.State.SettledToUtcTicks));
                    long at = r.State.Raid != null ? from : RoomAt(from);
                    // Ties by when it fell due, then by region id (the list is in that order).
                    if (next != null && (at > nextAt || (at == nextAt && since >= nextSince))) continue;
                    next = r; nextAt = at; nextSince = since;
                }
                if (striker != null && (next == null || striker.SettlesAtUtcTicks <= nextAt)) return Judge(struck, striker);
                if (next == null || nextAt > last) break;

                var came = new DateTime(nextAt, DateTimeKind.Utc);
                _at = nextAt;
                var trouble = TroubleRules.Roll(_realmId, next, came);
                bool raided = next.State.Raid != null;
                next.State.Raid = null;
                if (trouble == null && raided) continue;
                if (trouble == null)
                {
                    // The region is full, or no place is free: it waits, due, until one is.
                    waiting.Add(next);
                    continue;
                }
                TroubleStrikes.Aim(_realmId, next, trouble, came);
                next.State.Troubles.Add(trouble);
                next.State.Arrivals++;
                next.State.Progress = 0;
                next.State.DueSinceUtcTicks = 0;
                next.State.SettledToUtcTicks = nextAt;
                _arrivals.RemoveAll(t => t <= nextAt - TroubleRules.CapWindow.Ticks);
                _arrivals.Add(nextAt);
                return new TroubleEvent { Region = next, Trouble = trouble, At = came };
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

        private TroubleEvent Judge(TendedRegion land, TroubleStanding trouble)
        {
            var at = new DateTime(trouble.SettlesAtUtcTicks, DateTimeKind.Utc);
            _at = Math.Max(_at, at.Ticks);
            bool watched = _online.Contains(at);
            // Of this absence: before they came back, or after they left again.
            int broken = _broken.Count(t => at < _online.From ? t < _online.From.Ticks : t >= _online.Until.Ticks);
            var strike = TroubleStrikes.Strike(_realmId, land, trouble, _kingdom, at, watched || broken < TroubleStrikes.MostBroken);
            if (strike.Broke != null && !watched) _broken.Add(at.Ticks);
            return new TroubleEvent { Region = land, Trouble = trouble, At = at, Strike = strike };
        }

        /// <summary>When a region's next trouble fell due, or falls due.</summary>
        private long DueSince(TendingState state) =>
            state.Raid != null ? state.SettledToUtcTicks : state.DueSinceUtcTicks != 0 ? state.DueSinceUtcTicks : TroubleRules.DueAt(state, _online);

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
