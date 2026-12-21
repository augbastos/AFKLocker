# Observing why a monitor lights up

A small diagnostic for the case "my external monitor lights up at night". It is
run from a copy of this repository. It is not installed, is not part of
`AFKLocker.exe`, and works beside any installed version without touching it.
Tested on Windows.

It only watches. It never locks, never turns a display on or off, changes no
setting, needs no administrator rights and starts nothing at sign-in.

## The two commands

From the repository folder. A quick answer, with steps you do by hand
(10 minutes, or press Ctrl+C when done):

```powershell
powershell -ExecutionPolicy Bypass -File tools\Observe-Displays.ps1 -Guided
```

Passive observation during normal use, for example overnight (up to 24 hours):

```powershell
powershell -ExecutionPolicy Bypass -File tools\Observe-Displays.ps1 -Hours 12
```

Keep the terminal window open. `-ExecutionPolicy Bypass` applies to that one
process only. The program does not keep the PC awake; if it sleeps, the resume
is recorded.

## Reading the summary

- A screen lit up while locked **with fresh input**: something moved the mouse or
  pressed a key less than 3 seconds before. A person does this, and so does a
  remote-control program; Windows does not say which.
- **With no fresh input**: no key or mouse did it. The monitor, Windows or another program did.
- **Monitor or device changes**: some monitors that wake on their own show up
  only here. Any device being added or removed (a USB stick too) also counts, so
  look at how many changed the number of monitors.

"Lit up" means Windows reported the display going from off to on. A monitor that
lights without Windows noticing cannot be seen by this program. An empty result
does not prove that nothing happened.

In guided mode, a tick means the expected event was seen, not that you did the
step. In step 2, any input while locked counts.

## What is recorded

One CSV file per run, at most 1 MB, in `%LOCALAPPDATA%\AFKLocker\observe\`
(or the new file given with `-LogPath`):

| Column | Content |
| --- | --- |
| `utc` | time in UTC |
| `event` | observation started or ended; display on, off or dimmed; lid opened or closed; topology change; resume; power source; battery range (20% steps) |
| `count` | identical events within one second share a line |
| `locked` | `yes`, `no` or `unknown` |
| `monitors` | how many monitors Windows reports |
| `seconds_since_input` | `0-2`, `3-60`, `>60` or `unknown` |

Nothing else: no window titles, process names, user or computer name, monitor
names or serial numbers, keys or network data. Nothing is sent anywhere. While
starting, the script compiles itself in a temporary folder and removes it.

## Removing the log

The program prints the file path and the command to delete it. To delete every
log it has made in the default place:

```powershell
Remove-Item -Recurse "$env:LOCALAPPDATA\AFKLocker\observe"
```

## Checking the program

```powershell
powershell -ExecutionPolicy Bypass -File tools\Observe-Displays.ps1 -SelfTest
```

It feeds made-up events to the logic, observes nothing, and exits non-zero on
failure.
