# /// script
# requires-python = ">=3.11"
# ///
"""Makes up two months of usage, for the showcase video: usage.db and settings.json in the folder given.

    uv run scripts/demo-data.py artifacts/demo

Nothing here is real: the accounts and quotas below are invented, and so are the readings and tokens in between.
Set AVACODESTATS_DATA to the folder to open the app on it (its tables are the ones UsageStore and TokenStore make).
"""
import json
import random
import sqlite3
import sys
from bisect import bisect_right
from datetime import datetime, timedelta, timezone
from pathlib import Path

DAYS = 63
MONTH, WEEK, FIVE_HOURS = "month", timedelta(days=7), timedelta(hours=5)
WORK, HOME = "demo-work", "demo-home"  # GitHub logins; the showcase shows them as work-account and personal-account

# Provider, account, quota, its name, plan, size, period, hours until it resets, used now, used by the end of the
# periods before it (the latest first). A monthly quota has the days it is ahead of an even pace instead of what is used.
QUOTAS = [
    ("github-copilot", WORK, "premium_interactions", "Premium requests", "business", 1500, MONTH, None, 1.3, [1290, 1420]),
    ("github-copilot", HOME, "premium_interactions", "Premium requests", "individual_pro", 300, MONTH, None, -9.5, [212, 164]),
    ("claude-code", "default", "weekly_all", "Weekly", "Claude max", 100, WEEK, 59, 67, [81, 93, 72, 88, 64, 79, 58, 70]),
    ("claude-code", "default", "weekly_scoped_fable", "Weekly · Fable", "Claude max", 100, WEEK, 59, 41, [52, 38, 61, 47, 22, 55, 30, 18]),
    ("codex", "default", "primary_10080", "Weekly", "ChatGPT pro", 100, WEEK, 64, 93, [86, 71, 100, 77, 92, 58, 84, 61]),
    ("antigravity", "default", "3p-5h", "Claude & GPT · 5-hour", "Google AI Ultra", 100, FIVE_HOURS, 2.6, 21, 60),
    ("antigravity", "default", "gemini-5h", "Gemini · 5-hour", "Google AI Ultra", 100, FIVE_HOURS, 2.6, 44, 90),
    ("antigravity", "default", "3p-weekly", "Claude & GPT · Weekly", "Google AI Ultra", 100, WEEK, 107, 19, [35, 48, 27, 31, 40, 22, 36, 29]),
    ("antigravity", "default", "gemini-weekly", "Gemini · Weekly", "Google AI Ultra", 100, WEEK, 107, 49, [66, 74, 59, 82, 70, 63, 77, 54]),
    ("grok-bot", "default", "weekly", "Weekly", "Grok Bot Super", 100, WEEK, 134, 11, [30, 45, 24, 38, 27, 33, 19, 41]),
]

# Whose logs, model calls on a working day, tokens per call (1 = 65,000) and how often each model is picked.
TOOLS = [
    ("claude-code:default", 560, 1.25, {"claude-opus-5-5": 6, "claude-sonnet-5-5": 3, "claude-fable-5-2": 1, "claude-haiku-5-5": 1}),
    ("codex:default", 250, 1.6, {"gpt-6.2-sol": 6, "gpt-6.2-astra": 2, "gpt-6.1-terra": 1}),
    ("github-copilot:~local", 130, 1.1, {"claude-opus-5.5": 3, "gpt-6.2-sol": 2, "gemini-4-neon": 1, "mai-code-2-flash": 1}),
    ("antigravity:~local", 45, 0.9, {"gemini-4-neon-xhigh": 1}),
]

rng = random.Random(63)
now = datetime.now().astimezone().replace(microsecond=0)
midnight = now.replace(hour=0, minute=0, second=0)
first = midnight - timedelta(days=DAYS)


def iso(t):
    return t.astimezone(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.") + f"{t.microsecond // 1000:03d}Z"


def busy(t):
    """How much is going on: most of it in office hours, some in the evening and at the weekend, nothing at night."""
    if t.weekday() >= 5:
        return 0.3 if 10 <= t.hour < 22 else 0
    return 1 if 9 <= t.hour < 18 else 0.4 if t.hour == 8 or 18 <= t.hour < 23 else 0


# ---------- quotas: a reading at most every hour, on a curve that climbs when something is going on ----------

STEP = timedelta(minutes=10)
before_first = first - timedelta(days=62)  # a period can have started two months before the first reading
steps = [before_first + i * STEP for i in range(int((now - before_first) / STEP) + 1)]
climb = [0.0]
for at in steps[1:]:
    climb.append(climb[-1] + busy(at) * rng.uniform(0.2, 1.8) + 1e-6)


def climbed(t):
    return climb[max(0, bisect_right(steps, t) - 1)]


def periods(length, resets_in, used, before):
    """Every period as (start, end, used by its end or until now), the current one last."""
    if length == MONTH:
        result, end = [], (midnight.replace(day=1) + timedelta(days=32)).replace(day=1)
        for part in [used, *before]:
            start = (end - timedelta(days=1)).replace(day=1)
            result.append((start, end, part))
            end = start
    elif length == FIVE_HOURS:  # opens with the first use, so most of the day there is none
        end = now + timedelta(hours=resets_in)
        result = [(end - length, end, used)]
        day = midnight - timedelta(days=1)
        while day > first:
            result += [(day + timedelta(hours=h), day + timedelta(hours=h + 5), rng.uniform(8, before)) for h in (14, 9) if rng.random() < 0.6]
            day -= timedelta(days=1)
    else:
        end = now + timedelta(hours=resets_in)
        result = [(end - length * (i + 1), end - length * i, part) for i, part in enumerate([used, *before])]
    return result[::-1]


def readings(provider, account, metric, name, plan, size, length, resets_in, used, before):
    if length == MONTH:
        start, end, _ = periods(length, None, 0, [])[0]
        used = round(size * min(0.97, max(0.03, (now - start) / (end - start) + used / (end - start).days)))
    for start, end, by_the_end in periods(length, resets_in, used, before):
        until, zero = min(end, now), climbed(start)
        share = by_the_end / max(1e-9, climbed(until) - zero)
        at, last = start, None
        while at < until:
            value = (climbed(at) - zero) * share
            value = float(round(value)) if size != 100 else round(value, 1)
            if at.hour >= 7 and at >= first and (value != last or at.hour in (7, 12, 17, 22)):  # the PC is off at night
                yield (provider, account, metric, name, iso(at), value, size, 0, iso(start), iso(end), plan)
                last = value
            at += timedelta(hours=1) if length != FIVE_HOURS else timedelta(minutes=20)
        if first < end < now:
            yield (provider, account, metric, name, iso(end - timedelta(minutes=5)), float(round(by_the_end, 1)), size, 0, iso(start), iso(end), plan)
    yield (provider, account, metric, name, iso(now), float(by_the_end), size, 0, iso(start), iso(end), plan)


# ---------- tokens: model calls in a few sessions a day ----------

def calls(source, per_day, size, models):
    tool = source.split(":")[0]
    for d in range(DAYS + 1):
        day = first + timedelta(days=d)
        # A little more every week. Today gets a whole day's work, however early it is.
        count = per_day * (0.75 + 0.35 * d / DAYS) * rng.uniform(0.6, 1.35) * (1 if day.weekday() < 5 or d == DAYS else 0.22)
        opens = [day + timedelta(minutes=m) for m in range(0, 1440, 5)]
        hours = [t for t in opens if busy(t)] if d < DAYS else [t for t in opens if t <= now]
        sessions = [(rng.choice(hours), rng.choices(list(models), models.values())[0]) for _ in range(rng.randint(3, 8))]
        for i in range(int(count)):
            s = rng.randrange(len(sessions))
            at = sessions[s][0] + timedelta(seconds=rng.expovariate(1 / 3600), milliseconds=rng.randrange(1000))
            tokens = rng.lognormvariate(0, 0.7) * size
            yield (source, f"{tool}-{d}-{i}", iso(at if at < now else now - timedelta(seconds=rng.uniform(1, 600))), f"{tool}-{d}-{s}", sessions[s][1],
                   int(900 * tokens), int(61000 * tokens), int(2300 * tokens) if tool == "claude-code" else 0,
                   int(600 * tokens) if tool == "claude-code" else 0, int(830 * tokens), "fast" if rng.random() < 0.03 else "standard")


# ---------- the files ----------

folder = Path(sys.argv[1] if len(sys.argv) > 1 else "artifacts/demo")
folder.mkdir(parents=True, exist_ok=True)
marker = folder / "made-up.txt"  # without it, nothing here is replaced and --tour doesn't film
if any(folder.iterdir()) and not marker.exists():
    sys.exit(f"{folder} holds other files; choose a folder of its own.")
marker.write_text("The usage in this folder is made up, by scripts/demo-data.py.\n", encoding="utf-8")
for name in ("usage.db", "usage.db-wal", "usage.db-shm"):
    (folder / name).unlink(missing_ok=True)

db = sqlite3.connect(folder / "usage.db")
db.executescript("""
    PRAGMA journal_mode = WAL;
    CREATE TABLE samples (
        id INTEGER PRIMARY KEY AUTOINCREMENT, provider TEXT NOT NULL, account TEXT NOT NULL, metric TEXT NOT NULL,
        metric_name TEXT NOT NULL, ts_utc TEXT NOT NULL, used REAL NOT NULL, entitlement REAL NOT NULL,
        unlimited INTEGER NOT NULL, period_start_utc TEXT NOT NULL, period_end_utc TEXT NOT NULL, plan TEXT);
    CREATE INDEX ix_samples_key_ts ON samples (provider, account, metric, ts_utc);
    CREATE TABLE token_events (
        source TEXT NOT NULL, event_id TEXT NOT NULL, ts_utc TEXT NOT NULL, session_id TEXT NOT NULL,
        model TEXT NOT NULL, input INTEGER NOT NULL, cache_read INTEGER NOT NULL, cache_write_5m INTEGER NOT NULL,
        cache_write_1h INTEGER NOT NULL, output INTEGER NOT NULL, speed TEXT NOT NULL, PRIMARY KEY (source, event_id));
    CREATE INDEX ix_token_events_ts ON token_events (ts_utc);
    CREATE INDEX ix_token_events_source_ts ON token_events (source, ts_utc);
""")
for quota in QUOTAS:
    db.executemany("INSERT INTO samples (provider, account, metric, metric_name, ts_utc, used, entitlement, unlimited,"
                   " period_start_utc, period_end_utc, plan) VALUES (?,?,?,?,?,?,?,?,?,?,?)", readings(*quota))
for tool in TOOLS:
    db.executemany("INSERT INTO token_events VALUES (?,?,?,?,?,?,?,?,?,?,?)", calls(*tool))
db.commit()
db.execute("PRAGMA wal_checkpoint(TRUNCATE)")
counts = [db.execute(f"SELECT COUNT(*) FROM {table}").fetchone()[0] for table in ("samples", "token_events")]
db.close()

subscriptions = list(dict.fromkeys((q[0], q[1]) for q in QUOTAS))
starred = ["antigravity:default:gemini-weekly", "claude-code:default:weekly_all", "codex:default:primary_10080",  # the film sets these three
           f"github-copilot:{WORK}:premium_interactions", "grok-bot:default:weekly"]
(folder / "settings.json").write_text(json.dumps({
    "activeProfile": "unified", "trayProfile": "unified", "themeMode": "dark", "brand": "avanade", "startWithWindows": False,
    "copilotLogsAccount": WORK, "starred": starred,
    "subscriptions": [{"provider": p, "account": a, "profile": "work" if a == WORK else "personal", "enabled": True} for p, a in subscriptions],
}, indent=2), encoding="utf-8")
print(f"{folder}: {counts[0]:,} readings of {len(QUOTAS)} quotas, {counts[1]:,} model calls")
