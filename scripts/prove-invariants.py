"""Run with Python 3 and z3-solver. Models, assumptions and code links: docs/invariants.md."""
from z3 import And, BoolVal, Bools, If, Implies, Ints, Not, Or, Solver, unsat, sat


def prove(label, pre, claim):
    s = Solver()
    s.add(pre)
    if s.check() != sat:
        raise AssertionError(label + ": vacuous or unknown premise")
    s.add(Not(claim))
    result = s.check()
    if result != unsat:
        raise AssertionError((label, result, s.model() if result == sat else s.reason_unknown()))
    print("UNSAT:", label)


# DailySchedule.WindowStart: integral local ticks since midnight, independent of DST.
day = 864_000_000_000
a, b, t = Ints("start end now")
valid = And(0 <= a, a < day, 0 <= b, b < day, a != b, 0 <= t, t < day)
inside = If(a < b, And(t >= a, t < b), Or(t >= a, t < b))
start = If(t >= a, a, a - day)
prove("window equals cyclic half-open interval", valid,
      inside == ((t - a) % day < (b - a) % day))
prove("overnight start belongs to this or previous local day", And(valid, inside),
      And(start <= t, t < start + (b - a) % day, start % day == a))

# Expire: lower bound over deadlines, initialized to infinity for the empty set.
bound, old, new, now = Ints("bound old new now")
prove("insert or renew preserves lower bound", bound <= old,
      And(If(bound < new, bound, new) <= old, If(bound < new, bound, new) <= new))
prove("skipping expiry is safe", And(bound <= old, now < bound), now < old)
ms, freq = Ints("ms freq")
ttl = If(2 * ms + 6000 > 8000, 2 * ms + 6000, 8000)
prove("valid sampling interval and timestamp conversion", And(ms >= 250, ms <= 60000,
      ms % 250 == 0, freq > 0, freq <= 10**9, freq % 1000 == 0),
      And(ttl >= 8000, ttl <= 126000, ttl > 2 * ms, ttl * freq < 2**63,
          (ttl * freq / 1000) * 1000 == ttl * freq))

# Receiver: induction per arbitrary application ID. Equivalent IDs share one map slot.
active, enabled, pending, due = Bools("active enabled pending due")
inv = Implies(pending, And(active, enabled))
zero, one = BoolVal(False), BoolVal(True)
prove("empty pending map", True, Implies(zero, And(zero, zero)))
for name, live, opted, queued in [
    ("start", one, enabled, If(active, pending, enabled)),
    ("clear or expire", zero, enabled, zero), ("disable", active, zero, zero),
    ("enable", active, one, If(enabled, pending, active)),
    ("remind", active, enabled, Or(pending, And(active, enabled, due))),
    ("consume", active, enabled, zero), ("other app", active, enabled, pending)
]:
    prove("pending subset: " + name, inv, Implies(queued, And(live, opted)))
n = Ints("n")[0]
prove("active cap before insertion", And(n >= 0, n < 64), n + 1 <= 64)
delay, elapsed = Ints("delay elapsed")
repeat = And(delay != 0, enabled, Not(pending), elapsed >= delay)
prove("reminder cannot preempt initial event or fire early",
      And(delay >= 0, elapsed >= 0), Implies(repeat, And(Not(pending), delay > 0, elapsed >= delay)))

# RuleState.Update: symbolic one-step induction over a fixed rule, nondecreasing time.
initialized, armed, on, first, flash, has_since = Bools("init armed on notifyInitial flash since")
match, hold, age, normal = Ints("match hold age normal")
pre = And(match >= -1, match <= 1, hold >= 0, age >= 0, normal >= 0,
          Implies(on, And(initialized, armed, has_since, age >= hold)),
          Implies(has_since, And(initialized, armed)))
armed1 = If(initialized, armed, Or(first, match == 0))
buffer = And(flash, Or(has_since, Not(armed1)), normal < 3000)
keep = And(match == 0, buffer)
age1 = If(has_since, age, 0)
on1 = Or(And(keep, on), And(match == 1, armed1, age1 >= hold))
since1 = Or(And(keep, has_since), And(match == 1, armed1))
prove("active implies armed and hold met", pre, Implies(on1, And(armed1, since1, age1 >= hold)))
prove("unknown cancels hold", And(pre, match == -1), Not(Or(on1, since1)))
prove("initial suppression", And(pre, Not(initialized), Not(first), match == 1), Not(on1))
prove("normal buffer is strictly below three seconds", And(pre, match == 0, normal >= 3000),
      Not(Or(on1, since1)))

# Chebyshev tolerance and the byte permutation used by TrayImage.BgraPixels.
r, g, b, tol = Ints("dr dg db tolerance")
maximum = If(r >= g, If(r >= b, r, b), If(g >= b, g, b))
prove("RGB distance", And(r >= 0, g >= 0, b >= 0),
      (maximum <= tol) == And(r <= tol, g <= tol, b <= tol))
i = Ints("i")[0]
prove("ARGB reversal is an involution within each pixel", And(i >= 0, i < 4),
      And(3 - i >= 0, 3 - i < 4, 3 - (3 - i) == i))

# Rust: induction over the ring index and nonnegative bin sums in icon::analyze.
cursor, pixels = Ints("cursor pixels")
prove("icon ring stays bounded", And(cursor >= 0, cursor < 4), And((cursor+1)%4 >= 0, (cursor+1)%4 < 4))
prove("pixel sums and color percentages fit u32", And(pixels >= 0, pixels <= 512 * 512),
      And(pixels * 255 < 2**32, pixels * 100 < 2**32))

# Detector::pulse. While inactive the old counter was either empty or one,
# in which case first == last. Active calls only refresh last. Times in ns.
last, first, now, count = Ints("last first now count")
old_inv = Or(And(count == 0, last == -1, first == -1), And(count == 1, first == last, last >= 0),
             And(count == 2, first >= 0, last >= first))
pre = And(now >= 0, now >= last, old_inv)
accept = Or(last < 0, now - last >= 150_000_000)
reset = Or(first < 0, now - first > 1_100_000_000)
count1 = If(And(accept, count < 2), If(reset, 1, count + 1), count)
first1 = If(And(accept, count < 2, reset), now, first)
last1 = If(accept, now, last)
start = And(accept, count != 2, last >= 0, now - last <= 1_100_000_000)
prove("pulse transition preserves inactive normal form", pre,
      Or(And(count1 == 1, first1 == last1, last1 >= 0),
         And(count1 == 2, first1 >= 0, last1 >= first1)))
prove("pulse trigger unchanged without first and count", pre, start == And(count != 2, count1 == 2))
prove("pulse active state unchanged", pre, Or(count == 2, start) == (count1 == 2))

# IconHistory.Record: when full, the per-app eviction precedes the global one.
group, total = Ints("group total")
evicted = If(group == 16, 1, 0)
inserted = total + 1 - evicted
prove("history upper bounds after a new fingerprint", And(group >= 0, group <= 16, total >= group, total <= 512),
      And(group + 1 - evicted <= 16, inserted - If(inserted > 512, 1, 0) <= 512))

# A change to one instance can change the per-app union only if that instance changed.
before, after, others = Bools("before after others")
prove("unchanged membership permits skipping aggregation", before == after,
      Or(before, others) == Or(after, others))
prove("removing one active instance preserves the others", And(before, others), Or(after, others))

# Tracked::request_sample after a successful enqueue, even with missed periods.
deadline, period, now = Ints("deadline period now")
future = If(deadline + period <= now, now + period, deadline + period)
prove("next request deadline advances into the future", And(period > 0, now >= deadline),
      And(now < future, future <= now + period))
# Thumbnail: one axis at a time, then the last byte of a four-byte pixel.
axis, scale, dst, x = Ints("axis scale dst x")
prove("thumbnail dimensions", And(1 <= axis, axis <= 512, scale >= axis, scale >= 32,
      scale <= 512, dst == If(axis*32/scale > 0, axis*32/scale, 1)), And(1 <= dst, dst <= 32))
prove("nearest neighbor samples within source", And(1 <= axis, axis <= 512, 1 <= dst, dst <= 32,
      x >= 0, x < dst), And(x*axis/dst >= 0, x*axis/dst < axis))
w, h, col, row = Ints("w h col row")
prove("last ARGB byte in range", And(w >= 1, w <= 512, h >= 1, h <= 512,
      col >= 0, col < w, row >= 0, row < h), (row*w+col)*4+3 < w*h*4)

# Bundle.Select and Command, after successful architecture and version parsing.
# Versions map to their ranks in lexicographic order. No other writer on target.
old, bundled = Ints("old bundled")
missing, verified, moved = Bools("missing verified moved")
install = Or(missing, old < bundled)
replaced = And(install, verified, moved)
final = If(replaced, bundled, old)
prove("bundle does not downgrade", And(Not(missing), old >= 0, bundled >= 0), final >= old)
prove("verification failure preserves prior version", And(Not(missing), Not(verified)), final == old)
prove("equal version avoids replacement", And(Not(missing), old == bundled), Not(replaced))

# Pausing the main timer is only possible in an idle state.
visible, running, menu, dirty, scheduled, loaded = Bools("visible running menu dirty scheduled loaded")
stop = And(loaded, Not(visible), Not(running), Not(menu), Not(dirty), Not(scheduled))
prove("active, scheduled or dirty windows keep their timer", Or(visible, running, menu, dirty, scheduled),
      Not(stop))
