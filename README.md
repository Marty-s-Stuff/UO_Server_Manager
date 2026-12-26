# UO Shard Manager

**[Download UO Shard Manager (ZIP)](https://github.com/Marty-s-Stuff/UO_Shard_Manager/releases/latest/download/UO_Shard_Manager.zip)** · [what's new](https://github.com/Marty-s-Stuff/UO_Shard_Manager/releases/latest)

Run your own Ultima Online shard on a Windows PC, with:

- **the game server** ([ModernUO](https://github.com/modernuo/ModernUO)),
- **a login server** that players connect to, with one account for each player,
- **a website** where players make their own account, reset a lost password, and look up any character's paperdoll (**My UO**),
- **a control panel** in your browser: make shards, start, stop, back up, build the world, manage accounts,
- **automatic daily backups**, and restarts if the server crashes.

You change **one file** (`uosm.json`) and double-click **one file** (`setup.cmd`). No programming needed.

---

## What you need

- A Windows 10 or 11 PC that can stay on while people play.
- About 3 GB of free disk space, and an internet connection for the first setup.
- **Ultima Online's game files.** Install the free *Ultima Online Classic* client from EA ([uo.com](https://uo.com/client-download/)). You don't have to play it: the server only reads its map and art.
- **A game client for playing:** [ClassicUO](https://github.com/ClassicUO/ClassicUO/releases) (free). Players can use any standard client.

---

## Setup (about 5 minutes, plus waiting)

### 1. Put UO Shard Manager in a folder

[Download the ZIP](https://github.com/Marty-s-Stuff/UO_Shard_Manager/releases/latest/download/UO_Shard_Manager.zip) and unzip it to a short folder such as `C:\UOSM`.

### 2. Edit `uosm.json`

Right-click `uosm.json` → **Open with** → **Notepad**. Every setting has a note above it that explains it. For a first try, change just one:

- `"uoFolder"`: the folder where Ultima Online Classic is installed (the one with `tiledata.mul` in it). In File Explorer, click the address bar of that folder, copy it, and paste it between the quotes:
  `"C:\Program Files (x86)\Electronic Arts\Ultima Online Classic"`

Leave `"publicAddress"` empty for now: you'll play on this PC first. Save the file.

> **Tip:** keep the quotes `"` around words and the commas `,` at the ends of lines. If you break one, setup tells you which line to fix.

### 3. Double-click `setup.cmd`

Setup gets UO Shard Manager ready in one go:

- downloads .NET (Microsoft's free runtime) into the `dotnet` folder, without installing anything on Windows,
- builds the server (a few minutes the first time),
- makes the pictures for My UO from your game files,
- asks you for **two passwords**:
  - your **owner account**: the game account you play as, with full staff powers on every shard,
  - the **control panel**: a username (press Enter for `owner`) and its own password, at least 10 characters.

When it says **Setup done**, close the window.

### 4. Double-click `start.cmd`

This starts UO Shard Manager: the login server players connect to, the website, and the control panel, which opens in your browser. Sign in with your **control panel** username and password.

The login server keeps running after you close the window. Closing it only closes the panel, and `panel.cmd` opens the panel again.

### 5. Make your first shard

1. In the panel, click **＋ New shard**.
2. Give it a name (letters, digits, `-` and `_`), pick its **era** (for example T2A or AOS), and keep the suggested **game port**. Click **Next** until it's made.
   Below the eras are the **era packs** (see [Era packs](#era-packs)); picking an era switches on the ones that go with it.
3. On your new shard's page, click **Start**.
4. A new world is empty, so give it its towns' doors, signs, teleporters, moongates and monsters: under **World building**, click **All of the above**. It takes a few minutes, and the shard pauses while it runs.

You can make more shards the same way, for example one per era. Players see them all in the shard list after they sign in, with one account for all of them.

### Era packs

ModernUO gives a shard the features of its era. An era pack goes further and makes it *play* like that time: skills, fighting, shops, pets, creatures and start towns.

| Pack | For | What it does |
|---|---|---|
| **Authentic T2A** | The Second Age | plays like 1999: its skills, creatures, crafting menus and rules, moongates that follow the moons, and no Trammel |
| **T2A QOL** | on top of Authentic T2A | small conveniences that 1999 didn't have |
| **Authentic era pack** | Renaissance to Endless Journey | plays like one calm moment of the era you picked. The New shard page says which one, and what isn't there yet |

- When you make a shard, picking an era switches its packs on. Click a switch to turn one off.
- For a shard you already have, they're under **Shard settings** → **Era packs**, and they're **off** until you switch them on. They apply at the shard's next restart. Make a backup first, then run **Spawners** again on the shard's page to swap in the era's creatures.
- Some dates and numbers were never written down, so a few rules are a best guess.

### Already have your own ModernUO shard?

If you built ModernUO yourself (with your own changes, or just your own world), UO Shard Manager can run it as it is:

1. Start your ModernUO once on its own so it has its settings and era, then stop it.
2. In the panel, click **Import world**, next to **＋ New shard**. The wizard takes you through it:
   - **Your ModernUO**: paste its `Distribution` folder (the one with `ModernUO.exe` in it). The wizard checks it and shows its era.
   - **Name**: what the panel calls it.
   - **.NET**: importing builds a small part to match your ModernUO, which needs Microsoft's .NET SDK. If it isn't there yet, click **Get .NET** (a one-time download into UO Shard Manager's `dotnet` folder).
   - **Ports**: keep the suggested game port.
   - **Check and import**: it takes about a minute.
3. Click **Start it**. All the shard page's tools work on it, World building included.

What happens to your folder:

- UO Shard Manager builds its own small part (`ClaudeUO.dll`) to match your ModernUO and puts it in your `Assemblies` folder. It also sets your shard to listen only on this PC, so players come in through the login server.
- It runs there, with your world and your era, and is **never updated or replaced** by UO Shard Manager. Update your ModernUO yourself, with the shard stopped.
- If you **Delete** it in the panel, your folder is given back as it was (its own listener, without `ClaudeUO.dll`), so it runs on its own again.
- Players keep their characters: an account made on the website with the **same name** as their account in your world opens that account.

Your ModernUO needs to be close to the version UO Shard Manager uses. If it's too old or too different, adding it stops with a message, and nothing in your folder is changed.

---

## Play

1. Get ClassicUO: on its [releases page](https://github.com/ClassicUO/ClassicUO/releases), open **ClassicUO main release** and download `ClassicUO-win-x64-release.zip`. Unzip it to a folder such as `C:\ClassicUO`.
2. Double-click `ClassicUO.exe` once. It makes its settings file, `settings.json`, then says *"Your Ultima Online directory seems to be invalid"*. That's expected, because it doesn't know the folder yet. Click **OK**.
3. Open `settings.json` with Notepad and set these lines (leave the rest):
   - `"ip": "127.0.0.1",`: the server's address (`127.0.0.1` means this PC).
   - `"port": 2593,`: your `loginPort`.
   - `"ultimaonlinedirectory": "C:\\Program Files (x86)\\Electronic Arts\\Ultima Online Classic",`: the same folder as your `uoFolder`.
   - Leave `"clientversion"` empty: ClassicUO reads it from `client.exe` in your UO folder.
4. Start `ClassicUO.exe` again, and sign in as your owner account (`admin` unless you changed `ownerAccount`).
5. Pick your shard, make a character, and you're in.

---

## Let your friends play

1. **Find your public address.** Search "what is my IP" in your browser and copy the number. Or use a name you own (such as `play.myshard.com`) that points to it.
2. **Open two ports on your router** ("port forwarding") to this PC, both TCP:
   - `2593`: the game (`loginPort`)
   - `8080`: the website (`websitePort`)

   Every router has its own menus for this; search for your router's model and "port forwarding". When Windows asks whether to allow UO Shard Manager through the firewall, click **Allow**.
3. **Put the address in `uosm.json`**: `"publicAddress": "123.45.67.89"` (yours).
4. Run `setup.cmd` again, then `stop.cmd` and `start.cmd`.

Then send your friends:

- the **website**, `http://<your address>:8080/`, to make their account,
- the **game address**, `<your address>`, port `2593`, for the `ip` and `port` lines of their ClassicUO `settings.json`.

> **Lost passwords and approving sign-ups** need an email account to send from. Fill in `emailAddress` and `emailPassword` in `uosm.json`. For Gmail, `emailPassword` is an *app password* (Google account → Security → App passwords), not your normal password. To approve each new account by email, pick **Sign-up, you approve each one** on the panel's **Accounts** page (or set `"approveSignups": true`).

---

## Every day

| To | Double-click |
|---|---|
| Start UO Shard Manager and every shard, and open the panel | `start.cmd` |
| Stop every shard (saves first) and the login server; everyone playing is disconnected | `stop.cmd` |
| Open the control panel | `panel.cmd` |
| Apply a change to `uosm.json` | `setup.cmd`, then `stop.cmd` and `start.cmd` |
| Put open ports in `uosm.json`, when another program already uses one | `portfinder.cmd`, then `setup.cmd`, `stop.cmd` and `start.cmd` |

Backups happen by themselves every day at 4:00 AM, and the last 7 are kept. The panel's **Backups** page lists them and can put one back.

**Is your server rented (a VPS)?** Those backups are on it too, so keep copies at home. Open the panel at its public https address, and on the **Backups** page press **Get the script** under **Keep copies on your own computer**. Run the script once on your Windows PC and pick a folder: it copies new backups of every shard and the player accounts there every 6 hours while the PC is on. Its key can only download backups, and you can remove the PC on the same page. If the panel sits behind an extra sign-in such as Cloudflare Access, let the address `/pc-copies` through. You can also download any one backup there yourself.

Each shard's era and port are chosen when you make it in the panel. The panel can start, stop, back up or delete each one on its own.

Each shard's **⚙ Shard settings** page also has:

- **Messages**: a message of the day that players see when they enter, and announcements at set times or every so many minutes.
- **Also copy backups to**: a second folder on the server itself, such as another drive, that gets a copy of every backup that passes its check.
- **Shard name players see**: the name in the game's shard list and the panel. Its folder keeps its first name.
- **Copy the world**: for a test shard that follows a main one. Each time the chosen shard makes a scheduled backup that passes its check, this shard warns its players, restarts and takes a copy of that world. Its own world before the copy is kept on its Backups page as `pre-copy_<time>`.

## Looking after your server

- **Shards page**: this computer's free disk, memory and CPU. Each shard's page shows who's online, with **Kick** and **Ban**.
- **Theme** (at the bottom of the menu): six looks for the panel: Amber, Plain, Stone, 1998, DOS and Tavern. Each person's choice is kept in their own browser.
- **Accounts page**: accounts and invites, and **Who can make an account**: invite only, sign-up with your approval, open sign-up (the default), or open sign-up plus a new name and password typed in the game. The sign-up page follows your choice.
- **Staff page**: invite helpers by email. Each one chooses their own username and password, and you pick what they may do (start and stop shards, console commands, players, backups, settings, staff). Without an email account set up, the panel gives you the invite link to send yourself.
- **Staff log**: what everyone did in the panel, and the staff commands used in the game.
- **Alerts** (on the Host settings page): a Discord message, an email or both when a shard crashes, a backup fails, the login server goes down, the disk gets low or your PC hasn't copied the backups for 3 days.
- **Restore a player** (on the Backups page): puts one character's items from a backup into their bank, and their stats and skills if you want, without turning back the world for anyone else.

The panel opens only on this computer (`127.0.0.1`). To let helpers reach it from elsewhere, put something with HTTPS in front of it, such as a Cloudflare Tunnel or a reverse proxy. Never open its port on your router.

Forgot the panel password? In a command window in this folder, run `host\uosm panel-password`.

## Updating UO Shard Manager

When a new version is out, the panel's **Updates** page says so, with what changed.

1. Double-click **`update.cmd`**. It shows what's new and who's online, and asks **Update now? (Y/N)**.
2. It downloads and builds the new version while everything keeps running (a few minutes). If the build fails, nothing is changed.
3. Then it saves and stops your shards and the login server, switches over, and starts them again. **Players are disconnected for under a minute.**
4. Each shard keeps its game build until you press **Install** for it on the panel's **Updates** page. That tests the new build against the shard's own saves on a copy first, and **Roll back** is there if needed.

It never touches `uosm.json`, your shards, your accounts or the website's pictures. Shards you added from your own ModernUO are never updated.

If something's wrong after an update, **`update.cmd rollback`** (in a command window in this folder) puts back the version you had. Run `update.cmd` again to return to the new one.

---

## Custom clients (optional)

Any standard client can play, and that's the default. If you make your own client build and want only it to connect, have it add a tag to the end of its version text (for example ` MyShard-1`), and put the same tag in `"clientTag"`. Other clients are then turned away. Change the tag when you want everyone to update.

A tag keeps out the wrong client, not a determined cheater: anyone who knows the tag can copy it.

---

## When something goes wrong

| Problem | Fix |
|---|---|
| Setup says **typing mistake near line N** | Open `uosm.json` and check that line, and the one above it, for a missing `"` or `,`. |
| Setup says **isn't an Ultima Online folder** | `uoFolder` must be the folder with `tiledata.mul` in it. |
| ClassicUO says *client version seems to be invalid* | Your UO folder has no `client.exe`. Put the version in `settings.json`, for example `"clientversion": "7.0.95.0",`. |
| The client can't connect | Is `start.cmd` running? Are `ip` and `port` in ClassicUO's `settings.json` the same as your address and `loginPort`? For friends: are the ports forwarded, and the firewall allowed? |
| The panel doesn't open, or the browser shows some other page | Another program may be using its port. Run `portfinder.cmd`, then `setup.cmd`, `stop.cmd` and `start.cmd`. |
| The shard list is empty after signing in | Make a shard in the panel and start it (step 5). |
| A shard doesn't start | Open the panel: the shard page shows its status and recent errors. The logs are in `shards\<name>\Logs`. |
| The world is empty | Step 5: **World building** → **All of the above**. |

---

## For the technically minded

- `host\uosm.exe` is the manager. Run it with no arguments to see every command (`status`, `backup`, `restore`, `update`, `login account`, ...).
- The server is ModernUO, in `server\`. UO Shard Manager's own code is `server\Projects\ClaudeUO*`. It sits beside ModernUO's code rather than inside it, with three small hooks (`Distribution/Data/assemblies.json`, `ModernUO.slnx`, `Projects/Server/Mobiles/Mobile.Messages.cs`), so ModernUO updates stay easy to merge.
- Releases: see `RELEASING.md`. The updater reads the release address from `tools\update-source.txt`.
- Hosted shards listen on `127.0.0.1` only. Players always come in through the login server, which checks passwords, bans and lockouts.

## Support

UO Shard Manager is free. If it helps you run your shard, you can support it on Ko-fi:

[![Support UO Shard Manager on Ko-fi](https://storage.ko-fi.com/cdn/kofi2.png?v=3)](https://ko-fi.com/marty25846)

## License

GPL-3.0, like ModernUO, on which it is built (see `server\LICENSE`). My UO's picture maker includes code adapted from ClassicUO (BSD 2-Clause; its notice is in `server\Projects\ClaudeUO.ArtExport\Bwt.cs`).

Ultima Online is a trademark of Electronic Arts. This project includes none of EA's game files: you supply your own.
