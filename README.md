Requires the [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) to play — download the SDK only if building from source.
 `peersu!` is not affiliated with or endorsed by ppy Pty Ltd or osu!.

<p align="center">
  <img width="260" alt="peersu! logo" src="assets/lazer.png">
</p>

[James](https://osu.ppy.sh/users/7417094) was here.

# peersu!

**peersu!** is an unofficial 2-player real-time co-op fork of [osu!lazer](https://github.com/ppy/osu) where two players share a single playfield by splitting **Aim** and **Tap** roles over Steamworks peer-to-peer networking (zero port forwarding required). The goal is to mimic the feeling of playing this split-input mode without requiring you to be right next to each other in-person for a lag free experience. Obviously this can never be 100% perfect over the internet, but I've thought of a few ways to make it feel as close as possible.

It uses your existing `osu!` directory (`%APPDATA%\osu`) for beatmaps, skins, and settings, so you don't have to redownload everything. Score submission to official osu! servers is blocked in code—all plays stay strictly local and are never sent to Bancho.

## Features

- **Steamworks P2P networking:** Host or join with a room code over Steam—no port forwarding required.
- **LAN mode:** Toggle **Enable LAN connection** in settings to host or join directly by local IP (default port `48000`) with no Steam relay overhead.
- **Shared menu cursor:** Displays your partner's live cursor and clicks on menus during a co-op session.
- **Split Aim & Tap co-op:** Two players share a single playfield in real time—one controls the cursor (**Aim**) while the other handles clicking/keys (**Tap**).
- **Balanced (default):** Both players start at the same time while keeping their zero-latency local hit feedback (**Tap** uses Aim-bias local registration, **Aim** uses Tap-bias `relax`-style prediction). The **Tap** player sends map-clock-timestamped clicks, the **Aim** player evaluates each click timestamp (and every 1 ms while held) against where the cursor was at that exact time, and both clients reconcile to the result.
- **Aim bias:** The **Aim** player is authoritative for hit judgements and gets an `RTT / 2` map clock offset so incoming taps line up with their view. The **Tap** player's client reconciles any mismatch with the Aim player's judgements and uses a hybrid cursor-margin + 300-window timing gate to prevent both clients having different circles hit.
- **Tap bias:** The **Tap** player is authoritative for hit judgements and gets an `RTT / 2` map clock offset so incoming cursor movement lines up with their view. The **Aim** player's client uses `relax`-style hit registration and reconciles any mismatch against the Tap player's judgement.
- **Unfiltered:** Neither player holds exclusive hit authority and no `RTT / 2` map clock offset is applied. Both clients simulate locally while the host acts as the HUD authority. This is for players with abnormally low ping or LAN connection.
- **Free song select:** Both players browse their own beatmap libraries independently. Either player can send a **map request** with a live preview (art, audio, and rate mods) for the other player to accept or deny.
- **Mirrored song select:** One player drives the carousel and the other player mirrors their viewport, filters, selection, and mods in real time.
- **Unowned beatmap support (P2P file sharing):** If your partner picks or requests a map you don't have locally, `peersu!` streams the preview audio and per-difficulty background over Steam P2P during song select, and can download the map from mirrors or transfer it directly from your partner over P2P when starting.
- **Client-side Approach Rate:** When both players have **Difficulty Adjust (DA)** enabled, CS, OD, HP, and Extended Limits stay synced while **Approach Rate (AR)** remains client-local so each player can use their preferred AR. DA is now compatible with EZ and HR.

## Quick start (Windows x64)

1. Download and extract the latest `peersu!` release zip from the **Releases** page.
2. Make sure **Steam** is running and logged in (P2P networking currently uses Steam App ID `480` via `steam_appid.txt`).
3. Run `peersu!.exe`.
4. Open **Settings → Peersu!**, then click **Host** to generate a room code or enter your friend's code and click **Join**.

## Beatmap mirrors & optional osu! login

- **Beatmap downloads** use community mirrors (`osu.direct` → `catboy.best` → `nekoha.moe`) with no login required.
- **Beatmap listing / search** works without signing in via public mirrors (`catboy.best` → `osu.direct`).
- **Global leaderboards and personal scores** are optional: you can register your own osu! OAuth application in your osu! account settings and enter your Client ID and Client Secret under **Settings → Peersu!**.
- **Read-only OAuth:** `peersu!` only requests read-only scopes (`identify`, `public`, and `friends.read`), disables official password login, and stores tokens separately from your main `osu!` session.

## Building from source

To compile and package `dist\peersu!\` yourself on Windows (requires the .NET 10 SDK):

```powershell
./package-release.ps1
```

## License

Built on [osu!lazer](https://github.com/ppy/osu), licensed under the MIT License — see [LICENCE](LICENCE) for details.
