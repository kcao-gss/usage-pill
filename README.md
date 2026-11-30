# Usage Pill

[![CI](https://github.com/kcao-gss/usage-pill/actions/workflows/ci.yml/badge.svg)](https://github.com/kcao-gss/usage-pill/actions/workflows/ci.yml)
[![Release](https://github.com/kcao-gss/usage-pill/actions/workflows/release.yml/badge.svg)](https://github.com/kcao-gss/usage-pill/actions/workflows/release.yml)

![The pill, three rings at the default size](docs/images/pill.png)

Usage Pill is a small always-on-top Windows pill that shows your Claude subscription
usage as three ring gauges. It sits on your desktop, polls the same numbers the
`/usage` command in Claude Code shows, and stays out of the way otherwise: no
window chrome, no taskbar button, no Alt+Tab entry, click-through avoided but
never focus-stealing. It picks up your Claude Code login from Windows and from
WSL, whichever signed in last.

## Download

Grab the latest build from the [Releases page](https://github.com/kcao-gss/usage-pill/releases).
Two zips are published for every release:

| Download | Size | Needs |
|---|---|---|
| `UsagePill-<version>-win-x64-self-contained.zip` | about 68 MB | nothing, it runs as-is |
| `UsagePill-<version>-win-x64-framework-dependent.zip` | under 1 MB | the [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0/runtime) |

Unzip anywhere and run `UsagePill.exe`. Checksums for both are in `SHA256SUMS.txt`
on the release. Requires Windows 10 or 11 on x64, and Claude Code signed in on the
same machine, on Windows or in WSL.

## What the rings mean

Left to right (or top to bottom in vertical layout): the 5 hour session window, the
weekly all-model limit, and the weekly per-model limit. The number inside each ring
is the percentage **used**, not remaining.

Each ring's colour comes from its own value:

- **Your ring colour** (green by default, see **Ring color** under Settings) below the
  amber threshold (75% by default).
- **Amber** at or above the threshold.
- **Red** when the API itself reports that limit as critical, regardless of the
  threshold.
- **Grey** when a ring has no data or is switched off.

Every ring except the session ring can be switched off individually in Settings; the
session ring is always shown.

### Accounts billed by spend only

Some accounts, such as enterprise seats billed by usage, have no 5 hour or weekly limit at
all: the endpoint reports only a monthly spend cap. The pill detects this from the response
itself and budgets the cap instead, whatever the ring settings say. It shows three rings:

- **Today**: today's spend against today's share of the cap.
- **This week**: this week's spend, Monday to Sunday, against the week's share.
- **Month**: the share of the monthly cap spent.

The cap resets at midnight UTC on the 1st, the same reset claude.ai shows. Today's share is
what was left of the cap when the day began, spread evenly over the days left in the month,
today included. So a quiet day raises every later day's share, and an expensive day lowers
them. The week's share works the same way. Days and weeks follow your local time, so the
month's first and last days are partial: in US Central time, October runs from 7 PM on
September 30 to 7 PM on October 31. A week cut down to fewer than 4 days by the start or end
of the month joins the week next to it, so the first week of November runs from 7 PM on
October 31 to Sunday November 8.

- The today and week rings read, for example, `126` when you are 26% over the share. They
  turn amber at the threshold and red above 100. The month ring turns amber at the threshold
  and red when the API reports the spend as critical.
- The tooltip reads, for example:

  ```
  Today 126% - $40 of $32
  This week 41% - $90 of $217
  October 47% - $470.00 / $1000
  ```

- The tray icon shows today's ring.
- The detail card shows a row for each ring, a bar for each day of the month, and when the cap
  resets. A bar is red on a day that went over its share, and a dashed line marks an even
  split of the cap.
- With **Show the reset time as text** on, the slot shows what is left of today's share, such
  as `$19`, or how far over it you are, such as `+$8`.

The usage endpoint keeps no daily history, so the pill keeps its own in
`%APPDATA%\usage-pill\spend-ledger.json`. It only knows what it has seen. On the day you
install it, today and this week count from the first reading, and spend made while the pill
is closed counts toward the next day it runs.

When the account gets limits again, the pill goes back to its limit rings on the next poll.

## Getting it running

You need the .NET 8 Windows SDK. From WSL, `build.sh` wraps the Windows SDK so
builds run against a real Windows path:

```bash
./build.sh build     # compile
./build.sh test      # run unit tests
./build.sh run       # run the app
./build.sh publish   # produce UsagePill.exe
```

`./build.sh publish` produces a framework-dependent build at
`src/UsagePill/bin/Release/net8.0-windows/win-x64/publish/UsagePill.exe`. It still
needs the Windows .NET 8 desktop runtime installed to run.

## How it gets the data

Usage Pill reads the access token Claude Code stores in its credentials file and calls
`https://api.anthropic.com/api/oauth/usage`, the same endpoint behind Claude Code's
`/usage` command. When that token has expired, the pill renews it with the refresh token
in the same file and writes the new tokens back, the way Claude Code does. See
[When the login expires](#when-the-login-expires).

The request identifies itself as `claude-code/<version>`, because the endpoint picks a rate
limit bucket from that header. A client that does not name itself Claude Code is limited after
a handful of calls and then stays limited for hours, which would freeze the rings on stale
numbers.

It looks in every place you can be signed in on this machine:

- `%USERPROFILE%\.claude\.credentials.json`, the Windows login.
- `\\wsl.localhost\<distro>\home\<user>\.claude\.credentials.json` and the `root`
  equivalent, for each installed WSL distribution. Distribution names come from the
  registry, so no `wsl.exe` call is needed. Docker's internal distributions are skipped.

The token with the latest expiry wins, because that file belongs to the Claude Code
that signed in or refreshed most recently. A token that is past its own expiry, or that
the endpoint has rejected, drops to the bottom of that order, so another Claude Code on
the machine takes over. The pill never sends a token the endpoint has already rejected:
the endpoint answers a dead token that keeps asking with 429, and that 429 would hold
the pill off for up to an hour. A rejected token is sent again only once something
replaces it with a new one.
Once it has chosen, the pill keeps reading that one file every poll, which costs one file read and never
wakes a stopped distribution. It looks at all the locations again only at startup, when
the chosen file stops being readable, when its token passes its expiry, when the usage
endpoint rejects the token, and when the token lacks the `user:profile` scope.

A file whose token is empty does not count as a login at all. A token without the
`user:profile` scope, which the usage endpoint requires, ranks below every other token,
even an expired one: a refresh renews an expired token, but no refresh adds a missing
scope.

If no token on the machine carries the `user:profile` scope, the pill does not call the
endpoint at all. The session ring turns amber and shows `!`, and the tooltip and detail card
read "Login lacks usage access - run /login in Claude Code". The same happens when the
endpoint itself answers 403 naming that scope. Restarting Claude Code does not fix this;
signing in again with `/login` does, and the pill picks the new token up on its next retry.

### When the login expires

The access token expires after about eight hours. While Claude Code runs, it renews the
token in the credentials file before then. When no program renews it, the pill does:

- It waits until the token is past its expiry. It never renews early, so a running
  Claude Code, or another tool such as the Raycast Agent Usage extension, gets to renew
  first.
- It renews only the file it reads now, and it sends the refresh token to
  `https://platform.claude.com/v1/oauth/token` with Claude Code's client ID. That request
  names itself `usage-pill/<version>`: the token endpoint answers a `claude-code/` agent
  with 429.
- A renewal can replace the refresh token and make the old one invalid. So the pill writes
  the new tokens only while the file still holds the tokens it started from. If another
  program renewed the file in the meantime, the pill keeps that program's tokens and
  uses them.
- It changes only `accessToken`, `refreshToken` and `expiresAt`, and keeps every other
  field. It writes in place, so the file keeps its owner, its permissions and, in WSL,
  its `600` mode. A running Claude Code sees the change and uses the new token.

The session ring turns amber and shows `!`, and the tooltip and detail card read "Login
expired - start Claude Code to refresh", only when the pill cannot renew the token: the
file has no refresh token, the pill cannot write the file, or the token endpoint refused
the refresh token. The pill does not send a refused refresh token again. A token that the
usage endpoint rejects with 401 or 403 also shows this state. Start Claude Code, on
Windows or in WSL, and sign in with `/login` if it asks. No restart is needed: while the
login is expired the pill rereads the credentials file in 15 seconds and doubles that wait
up to your poll interval, so the rings go live within one poll interval of the new login.

## Using it

- **Left click** the pill to open the detail card: all three limits with their
  meters, extra usage credits, and reset times.
- **Right click** the pill (or the tray icon) for the menu: refresh now, show or
  hide the pill, settings, start with Windows, and quit. Refresh now does nothing within
  30 seconds of the previous poll or while a rate limit is being waited out: the endpoint
  answers a few requests within seconds with 429 and then refuses every request for about
  five minutes.
- **Drag** the pill to move it. Release it near or past a screen edge or corner and it
  snaps to float 8 px inside the edge. The position is saved.
- The **tray icon** draws the session percentage, so you can hide the pill and
  still see your session usage at a glance.

![The pill with the detail card open, showing all three limits, meters, extra credits, and the footer](docs/images/detail-card.png)

![The right-click menu: refresh now, show or hide pill, settings, start with Windows, quit](docs/images/tray-menu.png)

## Settings

Open Settings from the tray menu ("Settings...") or edit
`%APPDATA%\usage-pill\settings.json` directly.

![The Settings window](docs/images/settings.png)

- **Rings**: which of the two optional rings to show (weekly, all models and
  weekly, per model). The session ring cannot be turned off.
- **Ring size**: 24 to 48 px, default 32.
- **Vertical layout**: stacks the rings top to bottom instead of side by side.
- **Show the reset time as text**: adds the session reset time next to (or below)
  the rings.
- **Opacity**: 30 to 100%, default 92%. Applies on top of the background, so set it to
  100% for a pitch black AMOLED pill.
- **Background**: System (default) follows the Windows light or dark app theme; Dark
  and Light pin one; AMOLED makes the pill and the detail card solid black.
- **Ring color**: Green (default), Blue, Cyan, Violet, Pink or White. It replaces only
  the normal colour: amber above the threshold and red for a critical limit still win,
  and the tray icon and the detail card's meters use it too. Any other `#RRGGBB` works
  as `ringColor` in `settings.json`; an invalid value falls back to green.
- **Refresh every**: 1 to 60 minutes, default 5. A new interval counts from the last
  poll and never sends an extra request on its own: the pill polls at once only when
  the last poll is already older than the new interval, and a rate limit or login
  backoff in progress keeps its schedule.
- **Amber above**: the warning threshold, 1 to 100%, default 75%.
- **Start with Windows**: adds or removes a shortcut in your Startup folder. No
  registry writes.

All numeric settings are clamped to their valid range when loaded, so an edited or
corrupted `settings.json` cannot put the app in a broken state.

`settings.json` looks like this:

```json
{
  "pollIntervalMinutes": 5,
  "rings": { "session": true, "weeklyAll": true, "weeklyPerModel": true },
  "ringSizePx": 32,
  "orientation": "horizontal",
  "showResetTimeText": false,
  "background": "system",
  "ringColor": "#3ECF8E",
  "warnThresholdPercent": 75,
  "opacity": 0.92,
  "window": { "left": 40, "top": 40 },
  "startWithWindows": false
}
```

The ring size range and the vertical layout, side by side:

![The pill at the minimum 24 px ring size next to the pill at the maximum 48 px ring size](docs/images/sizes.png)

![The pill in vertical orientation](docs/images/vertical.png)

## Webhook push

The pill can POST to a webhook the first time its headline number (the percentage the tray
icon shows: the session ring, or Today for a spend-only account) crosses each threshold in a
local day. It is off until both a URL and a key are set.

### Settings page

Right-click the pill, choose **Settings...**. The right-hand column is the webhook:

- **Enable webhook push**: the on/off switch.
- **URL**: the endpoint, http or https.
- **Key**: shows only `set` or `not set`. The stored key is never displayed. Type a new key to
  replace it; leave it blank to keep the current one.
- **Thresholds**: percentages, comma separated, default `80, 100`.
- **Save** writes `webhook.json` and applies it to the running pill at once.
- **Send test** posts a test payload with the values currently in the form (saved or not) and
  shows the HTTP status code it got back.
- **Status** shows whether the webhook is active, and the time and result of the last post.

### Config file

The page edits `%APPDATA%\usage-pill\webhook.json`, which you can also write by hand (the pill
only writes it when you press Save):

```json
{
  "url": "https://example.com/hooks/usage",
  "key": "your-secret",
  "thresholds": [80, 100],
  "enabled": true
}
```

`thresholds` and `enabled` are optional (defaults `[80, 100]` and `true`). A file without them
still loads. Note that a build older than the settings page ignores `enabled`.

Environment variables override the file field by field:
`USAGE_PILL_WEBHOOK_URL`, `USAGE_PILL_WEBHOOK_KEY`, `USAGE_PILL_WEBHOOK_THRESHOLDS`
(comma separated, for example `80,100`). `"enabled": false` in the file wins over them. The page
says which fields the environment is overriding, without showing the values. Values outside
1 to 1000 are dropped.

`USAGE_PILL_DATA_DIR` moves every Usage Pill file (settings, webhook, state, ledger) out of
`%APPDATA%\usage-pill`. Use it to run a test instance with a dummy config.

### What gets sent

Each crossing sends `Authorization: Bearer <key>` and this body:

```json
{"usage_percent": 83, "threshold": 80, "timestamp": "2026-11-03T11:48:00-06:00", "source": "usage-pill", "window": "daily", "spent": 51.40, "limit": 62.33, "currency": "USD"}
```

A spend-only account's push also carries `spent` and `limit`, the money behind `usage_percent`
(spent in the window over its share), and `currency`, so a receiver sees $51.40 of $62.33 and not
only a percent. A session account's percent is not a share of money, so its push has none of the
three.

Each daily threshold fires once per local day. What has fired, and the last post's result, are kept in
`%APPDATA%\usage-pill\webhook-state.json`, so a restart does not refire. A network error or
5xx is retried up to 3 tries (2 s, then 4 s apart) in the background, never on the UI thread;
the only thing logged on failure is `webhook post failed: <status or exception type>`. The
URL and key are never logged.

**Send test** (settings page) and **Send webhook test** (tray menu) post `"threshold": 0` with
`"test": true` and `"window": "daily"`.

### Weekly pushes

A spend-only account's week also pushes, at 50, 80 and 100 percent, with `"window": "weekly"`.
`usage_percent` is the number the pill's **This week** ring shows, and `spent` and `limit` are the
ring's own spend and share:

```json
{"usage_percent": 44, "threshold": 50, "timestamp": "2026-11-26T12:24:20-06:00", "source": "usage-pill", "window": "weekly", "spent": 234.19, "limit": 530.30, "currency": "USD"}
```

The weekly thresholds are fixed and are not part of `webhook.json`. Each fires once per week and
all re-arm when the next week begins (Monday 00:00 local time). Every other push carries
`"window": "daily"`.

The state file names the week by its first day. A key from an earlier build that falls inside the
current week (the calendar Monday, for example) counts as the same week, so an upgrade does not
resend thresholds already sent.

## Status CLI

`usage-pill.exe` is a small console program for scripts and agents. It reads the same usage
endpoint, with the same logic, as the tray, and prints the tray's headline percentage, spend,
the reset time and which webhook thresholds were crossed today. It never prints the webhook key,
a token or the URL.

```
usage-pill status [--json] [--fresh]
```

Exit codes: `0` under 80%, `1` at 80% or more, `2` at 100% or more, `3` on an error or no data.
They are fixed, whatever thresholds the webhook uses. A reading is cached for 60 seconds so a
polling agent cannot hammer the usage endpoint; `--fresh` skips the cache.

```
> usage-pill status
Usage Pill: session 29%, resets 2026-11-03T17:00:00-06:00
Thresholds 80, 100 crossed today: none
> usage-pill status --json
{"ok":true,"exit_code":0,"headline_percent":29,"headline_kind":"session","resets_at":"2026-11-03T17:00:00-06:00","captured_at":"2026-11-03T15:41:07-06:00","thresholds":[80,100],"crossed_today":[],"fired_today":[]}
```

`headline_kind` is `session`, or `spend_today` for a spend-only account (which also gets a
`spend` object with today's spend and the month's). `crossed_today` is the thresholds the
reading is at or over now plus any the webhook already fired today; `fired_today` is just the
latter. On failure: `{"ok":false,"exit_code":3,"error":"..."}` with a fixed phrase, never raw
error text.

### Weekly budget (spend-only accounts)

A spend-only account also gets a `weekly` object and a `sources` object:

```json
"weekly":{"percent":44,"used":234.19,"limit":530.30,"week_start":"2026-11-23T00:00:00-06:00","week_end":"2026-11-30T17:59:00-06:00","resets_at":"2026-11-30T18:00:00-06:00","source":"derived"}
```

The usage endpoint reports a monthly spend cap only: no weekly limit, no `seven_day` window and no
daily cap. So the week is **derived by the pill, not an official limit**, and it is the pill's
**This week** ring, read by the pill, the webhook's weekly pushes and this object alike: there is
one definition of the week. The week runs Monday to Sunday in local time, and a short week at
either end of the month joins its neighbour. `used` is the spend since the week began from the
pill's own ledger. `limit` is what was left of the cap when the week began, spread evenly over the
days left in the month, for the days in the week. A quiet day therefore raises the later shares, and
the last week of a month can be longer than 7 days and so has a bigger limit. `percent` is
not capped at 100. It never changes the exit code, which stays on the daily headline.

`sources` labels each number: `endpoint` (straight from the usage endpoint) or `derived`
(computed by the pill). `month_used` and `month_limit` are `endpoint`; a session account's
`headline_percent` and `resets_at` are `endpoint` too; everything else is `derived`, and so is the
whole `weekly` object (`"source": "derived"`).

From an agent on Windows, call the exe by path (it sits next to `UsagePill.exe`), for example in
PowerShell:

```powershell
$s = & "$env:USERPROFILE\Documents\UsagePill-<version>-win-x64-framework-dependent\usage-pill.exe" status --json | ConvertFrom-Json
if ($LASTEXITCODE -ge 1) { "usage at $($s.headline_percent)%" }
```

From an agent in WSL, run the Windows exe through interop; stdout and the exit code come
through:

```bash
PILL='/mnt/c/Users/<you>/Documents/UsagePill-<version>-win-x64-framework-dependent/usage-pill.exe'
"$PILL" status --json; echo "exit=$?"
```

## When things go wrong

| What you see | What it means |
|---|---|
| All rings grey and empty, `--` inside | No poll has completed yet. Normal for the first few seconds after startup. |
| All rings grey and empty, `-` inside, tooltip "Claude Code not logged in" | No credentials file on Windows or in any WSL distribution could be read. Sign in with Claude Code. |
| Rings labelled Today, This week and the month instead of Session and Weekly | The account has no session or weekly limits, only a monthly spend cap. See [Accounts billed by spend only](#accounts-billed-by-spend-only). |
| Today and This week read 0 right after installing | The pill learns daily spend from its own readings, so on its first day it counts from the first one. |
| First ring amber and full with `!`, others grey, tooltip "Login expired - start Claude Code to refresh" | The access token has expired and the pill could not renew it: the file has no refresh token, the pill cannot write the file, or the refresh token was refused. Start Claude Code, run `/login` if it asks, then wait for the next poll. |
| First ring amber and full with `!`, others grey, tooltip "Login lacks usage access - run /login in Claude Code" | The token lacks the `user:profile` scope the usage endpoint requires. Run `/login` in Claude Code to sign in again. |
| Last good values shown, capsule dimmed to 60% opacity, grey dot on the first ring, tooltip "Rate limited, retrying at HH:MM" | The usage endpoint returned 429. The poller waits as long as the endpoint's `Retry-After` asks, or backs off from 5 minutes up to an hour without one, and retries automatically. Refresh now does not cut the wait short. |
| Last good values shown, capsule dimmed to 60% opacity, grey dot on the first ring, tooltip with an error summary | A network error or a 5xx response. The poller backs off and retries automatically. |

A failed poll never crashes the app and never blocks the UI; it just keeps showing
the last good values until the next successful poll.

## Design documents

- Spec: `docs/superpowers/specs/2026-09-14-usage-pill-design.md`
- Visual reference: `docs/superpowers/specs/2026-09-14-usage-pill-ui.html`
- Implementation plan: `docs/superpowers/plans/2026-09-14-usage-pill.md`
