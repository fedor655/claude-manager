<img src="docs/icon.png" width="88" alt="">

# Claude Manager

> К сожалению, этого описания пока нет на русском. Его можно перевести самостоятельно, например встроенным переводчиком браузера.

Shows the state of your Claude Code chats right in the sidebar of the Claude app, pauses them before you run out of usage, and tells how much this PC spends compared to your other devices. For Windows.

![The Claude Manager window: chats that are warm and chats that have cooled down, three limits with pause thresholds, charts of speed and acceleration, spending by day, and the most expensive chats](docs/screenshot.png)

*The numbers and chats in the screenshot are made up.*

## What it does

- **Shows the state of every chat in Claude itself.** Squares and lights in the sidebar say which chats are still warm, which are working or waiting for you, and which were cut off by a limit. See [below](#chats-in-the-sidebar).
- **Pauses at a threshold you choose.** Set a percentage for the 5-hour limit, the weekly limit and the weekly Fable limit. When usage gets there, every chat waits before its next request and resumes by itself after the reset. Subagents wait too. The Fable threshold only stops chats that use Fable.
- **Tells you why a chat is silent.** A paused chat shows the reason, the time it will resume, and a button to continue anyway.
- **Shows speed and acceleration.** See how fast each limit is being spent, hour by hour for the 5-hour limit and day by day for the weekly ones, whether you are speeding up or slowing down, and when you will reach your threshold.
- **Splits usage between your devices.** Claude only shows the total for the account. Claude Manager estimates which part of it came from this PC, and if it runs on your other computers too, it tells them apart. See [below](#who-spent-how-much).
- **Shows which chats have cooled down.** Claude keeps a chat in its prompt cache for about an hour. After that the first message processes the whole chat again. The window lists your big chats, warm and cold, with the share of the 5-hour limit that coming back takes, next to what a new chat takes. A chat that cools down while it is open says so above the prompt.
- **Estimates electricity.** See the kilowatt-hours behind your requests, and what they would cost in dollars, euros, pounds or roubles. It starts with a usual price, and you can enter your own.
- **Keeps a journal for good.** Hour by hour: who spent how much, how fast, speeding up or slowing down, with which models and in which chats. See it by days, weeks and months, or open the tables in Excel. Click a bar in any chart to see the messages, requests, tokens and most expensive chats behind it.

## Install

You need Windows 10 or 11, [Node.js](https://nodejs.org) 18 or newer, and Claude Code 2.1.288 or newer, in the desktop app or in a terminal, signed in with a Claude subscription.

```powershell
git clone https://github.com/fedor655/claude-manager
cd claude-manager
powershell -ExecutionPolicy Bypass -File install.ps1
```

Then open **Claude Manager** from the desktop. Everything is off at first: tick **Show in Claude** to see your chats in the sidebar, and set the thresholds and turn the pause on if you want it.

New chats use it right away. Chats that are already open are covered too, by a temporary hook that the installer adds to `~/.claude/settings.json`. At least one chat has to report the percentages, so open a new chat or type `/reload-plugins` in an open one. The window warns you if there is none.

There is no binary to download. The installer compiles the window on your PC with the C# compiler that comes with Windows.

- **Update:** run `git pull`, then `install.ps1` again. Settings and history are kept.
- **Remove:** run `uninstall.ps1`. Add `-All` to delete settings, history and the journal as well.
- **Language:** English and Russian. The installer picks one from your Windows settings, or takes `-Language en`.

## Chats in the sidebar

![Chats in the sidebar with squares, scales and white lights. One of them is orange with an exclamation mark, and the card under another one shows its numbers](docs/rows.png)

*Made-up chats.*

With **Show in Claude** turned on, the sidebar of the Claude desktop app tells you about every chat:

- **The square** is green while the chat is warm. Bright green runs down like sand in an hourglass and leaves dark green behind. Once it is all gone, the chat has cooled down and the square turns red. If Claude Code has prepared a summary of an open chat, the square stays green, because coming back is cheap anyway.
- **The scale** under the title is the context. It goes from green to red, a million tokens is full.
- **A white light** blinks while the chat is working. **A blue one** means an unread answer, and **a yellow one** that Claude is waiting for you. These are the app's own small dots, only bigger.
- **An orange chat with "!"** stopped in the middle, because a limit was reached or there was an error. It stays orange until you go on, for a week at most.
- **Point at a chat** to see everything about it: how long it stays warm, the context, what the next answer takes, and what the chat has spent since it began, in tokens, dollars at API prices and kilowatt-hours.

### Turn it on and off

- **On:** open Claude Manager and tick **Show in Claude**, above the list of big chats. Next to it you can choose between two looks: **Lights**, as in the picture, and **Fill**, with the same colors over the whole row.
- **Off:** clear the tick. Everything is gone at once.
- **Off for a while:** click the Claude Manager icon near the clock, and click it again to bring everything back. Windows usually keeps new icons behind the **^** arrow. Drag the icon next to the clock if you want it in sight.
- **After a restart of the PC** it is back once you open the window.

### How it gets there

Mods cannot draw in the sidebar, and Claude Manager does not touch the app's files. Instead a see-through window without a frame lies exactly above the sidebar and lets every click through. It learns where the rows are the way screen readers do, through Windows accessibility. Accessibility reports movement too late for scrolling. So while the list moves, the window takes pictures of the sidebar and shows them with the lights on top, about 90 times a second. That way the lights stay on their titles. The pictures are never saved.

It is an experiment, and there are limits:

- An update of the Claude app can move things around. Then nothing is shown until Claude Manager is updated.
- The app does not say which chat a row is, so it is found by its title. If several chats have the same title, the one used last is taken to be the first.

## Who spent how much

![The history of the weekly limit by months and what one of the computers has spent. Each computer has a color of its own](docs/devices.png)

*Made-up computers and numbers.*

**The journal** writes itself while the window or at least one chat is open, and nothing in it is ever deleted. It begins with everything that is still known about the last month. **Journal** opens the folder with the tables, one for each month and one with the totals: speed in percent of the 5-hour limit, acceleration, percent of the weekly limits, messages, requests, tokens, dollars at API prices, kilowatt-hours, models and chats.

**To tell your computers apart**, install Claude Manager on each of them, press **Devices…** and choose the same folder everywhere, for example one that you share in OneDrive. Give each computer a name there. A few minutes later every one of them shows what the others have spent, and it gets into the journals of all. Whatever is left belongs to phones, claude.ai and computers without Claude Manager. So far this exchange has only been tried with made-up computers on one PC, see the [roadmap](#roadmap).

Only numbers get into the shared folder: times, models and tokens. Titles of chats and texts stay on the computer they belong to. Each computer only writes its own files there, and computers with another Claude account are left out.

## How it works

Claude Manager has two parts:

- **A Claude Code mod** runs inside every chat. After each reply it saves the limit percentages that came with it, and before the next request it waits if a threshold is reached. The Fable percentage does not come with replies, so the mod asks the Claude desktop app for its usage summary. It also does this every ten minutes while your chats are idle, so that the charts show what other devices spend. No model is involved and no usage is spent.
- **A window** shows the data and saves your settings. While it is open, a new answer shows up in it within a few seconds. Maximize it on a big screen, and everything is larger and visible at once. The pause does not depend on it, so you can close it.

Until version 2.6 the program was called Limit Pause. Its folder and the mod are still called `limit-pause`, so your settings and history stay where they are.

Claude Code cannot load a mod into a chat that is already open. For such chats the installer adds a hook, the guard, which waits in the same way but relies on the percentages from chats that have the mod. It cannot show a message in the chat, so it opens the window when it starts a pause. Once those chats are closed, the window removes the hook. Before the change, your settings are copied to `~/.claude/limit-pause/settings.backup.json`.

If anything is missing or broken, chats keep running without a pause. They never hang because of missing data.

## How accurate it is

The account percentages are the ones Claude itself reports.

The split between devices is an estimate. The transcripts on this PC show what each request cost at API prices. Claude Manager compares that with how fast the account percentage grew, works out what 1% of the limit costs, and attributes the rest to other devices, including your phone and claude.ai. In simulations the result is usually within a quarter of the true value. For Fable it is rougher until enough readings have been collected.

Tokens, requests and dollars of each computer in the journal are counted, not estimated. Only their share of the limits is. Computers that share a folder use the best measure that any of them has found, so the more of them work alone now and then, the more exact it gets.

A reply can bring an old percentage, for example in a chat that was silent for hours. Inside a window usage only grows, so a lower percentage counts only after it has lasted for a minute and a half, or when the Claude app itself reports it. Then it is an early reset.

While no chat is open, there are no readings. What other devices spent in that time is spread evenly over it and drawn paler.

Electricity is the roughest number here. Anthropic publishes nothing about it, so the tokens are multiplied by [Simon P. Couch's estimate](https://www.simonpcouch.com/blog/2026-01-20-cc-impact/) of watt-hours per token. The real figure can be two to three times lower or two times higher.

## Privacy

Everything stays on your PC, and Claude Manager makes no network requests. It reads the transcripts in `~/.claude/projects` and the usage history kept by the Claude app. With the chats shown in the sidebar, it also reads the app's list of chats, the rows of its sidebar, and what the sidebar looks like while you scroll. In `~/.claude/limit-pause` it stores only numbers, times, and the ids and titles of chats, never the text of your conversations. If you choose a shared folder, it puts numbers, times, models and the name of the computer there, and nothing else.

## Good to know

- It relies on the transcript format and the mod interface of Claude Code, and both can change in an update. Tested with versions 2.1.288 and 2.1.355.
- The Fable percentage is only updated by chats in the Claude desktop app, not in a terminal.
- After a long pause the prompt cache has expired, so the first request costs more than usual.
- Claude Code can summarize a big chat by itself while you are away. Such a chat is cheap to come back to, so it is not listed as cold while it stays open. Once it is closed, only the transcript is left, and that does not mention the summary.
- A weekly pause can last for days. If you close the chat or restart the PC, the paused turn is lost.
- If you use several accounts on one PC, their spending is counted together.
- Model prices (`src/usage.mjs`) and usage promotions (`src/share.mjs`) are written into the code and need an update when they change.

## Development

```powershell
node --test test/unit.test.mjs   # rules, counting, estimates
node test/e2e.mjs                # the mod in a real claude.exe with a stand-in API, spends no usage
```

To check the band that a paused chat shows, copy `src/policy.mjs` to `src/mod/hooks` and run `claude plugin test src/mod`.

| Path | What is there |
| --- | --- |
| `src/mod` | the Claude Code mod |
| `src/policy.mjs` | pause rules, shared by the mod, the guard and the window |
| `src/guard.mjs`, `src/settings.mjs` | the hook for chats that were already open, and adding it to settings |
| `src/usage.mjs` | counting requests and tokens from transcripts |
| `src/share.mjs` | the split between this PC and other devices, speed and acceleration, history of weeks |
| `src/chats.mjs` | which chats have cooled down and what coming back costs |
| `src/journal.mjs` | the journal, the exchange between devices, the tables for Excel |
| `src/view.mjs` | everything the window shows, as JSON |
| `src/Panel.cs`, `src/*.xaml` | the window |
| `src/Rows.cs`, `src/rows.mjs` | the state of the chats in the sidebar: drawing it, and what is in the chats |

## Roadmap

For later, nobody is working on it right now.

**Several computers, for real.** The exchange through a shared folder is in the program, but it still has to prove itself between real computers:

1. Try it with two computers and a folder shared in OneDrive, then with one in Google Drive.
2. Make it easy to choose a folder that somebody else has shared. It can be a mere shortcut on your computer, and the present dialog only offers real folders.
3. Warn if the chosen folder goes nowhere, for example when OneDrive is not installed any more and only its folder is left.
4. Install without Git, and have a short text ready to send to the others.

## License

[MIT](LICENSE). This is an unofficial tool, made to feel at home next to the Claude app. It is not affiliated with or endorsed by Anthropic. Claude is a trademark of Anthropic.
