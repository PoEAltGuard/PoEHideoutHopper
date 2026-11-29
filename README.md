# PoE Trade Hideout Hopper

Press **F6** (anywhere, including in game) → the open PoE1 trade search clicks
**Travel to Hideout** on the next listing. One press = one listing.

| File | What it is |
|---|---|
| `poe-hideout-hopper.user.js` | Tampermonkey userscript (Firefox / Chrome) – finds listings, clicks the button, shows the indicator |
| `hotkey_helper.py` | Global hotkey helper (Python stdlib only) – a browser can't see keys while the game has focus |
| `hotkey_config.json` | Helper hotkeys / port / beeps (created on first run) |

## Setup

1. Install Tampermonkey in Firefox → *Create a new script* → paste `poe-hideout-hopper.user.js` → save.
2. Start the helper (leave the window open):
   ```powershell
   python C:\Users\Admin\source\repos\PoEBulkBuyer\hotkey_helper.py
   ```
3. Open/refresh your trade search. A panel appears bottom-right; the dot turns
   green ("global keys") once it's connected to the helper.

## Keys (defaults)

| Key | Action |
|---|---|
| F6 | Travel to the next listing's hideout |
| F7 | Reset – forget processed listings, start from the top |
| F8 | Pause / resume |

- Global keys: edit `hotkey_config.json`, restart the helper. Combos like `ctrl+F6` work.
- In-browser fallback keys (used only while the helper is off): `CONFIG.localHotkeys` at the top of the userscript.
- Beeps while in game: high = success, low = failed (sold/unavailable), two low = nothing left. Turn off with `"sounds": false`.

## Behaviour

- Listings are tracked by item id; each is processed once until you Reset (progress survives a page refresh).
- Rows with no / disabled "Travel to Hideout" button are skipped (grey bar). Done = green, failed = red.
- Only the button labelled exactly "Travel to Hideout" / "Teleport to Hideout" is clicked.
- Success/failure is read from the site's own API response. "Clicked (no response seen)" means the click happened but the response couldn't be matched.
- With several trade tabs open, only the one you focused last reacts.
- When paused, or when the helper is running, the script doesn't capture any browser keys.

## Notes

- The helper captures the keys globally, so F6/F7/F8 won't reach the game or other apps while it runs. Pick other keys if you need those.
- The trade page must stay open in a Firefox tab (it can be behind the game, but don't minimise Firefox or switch away from that tab, or the browser may slow it down).
- The site still applies its own rate limits to hideout travel.
