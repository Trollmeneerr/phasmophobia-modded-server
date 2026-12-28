# Phasmophobia Custom Server

Host your own Phasmophobia server, **with mod support**. Play with your friends using
[Phasmophobia Mods](https://github.com/Trollmeneerr/Phasmophobia-Mods), and share custom maps through the server. It runs on a normal PC,
which can be your gaming PC. You don't need to install anything else.

**[Windows](#windows)** · **[Linux](#linux)** · **[Let friends join](#let-friends-join)** · **[Compatibility](#compatibility)** · **[Problems](#problems)**

**[Download the server](../../releases)** and take the newest `Phasmophobia-Modded-Server` zip. It has both the Windows and the Linux program.

## Windows

1. **Unzip** it into a folder of your own, such as Documents.
2. Open the `Windows` folder and double-click **`PhasmoServer.exe`**.
3. If the firewall asks, click **Allow**.

Done. Leave the window open while you play; close it to stop the server.

> "Windows protected your PC"? The program isn't signed. If you trust where you got it, click **More info**, then
> **Run anyway**.

## Linux

For 64-bit Intel and AMD PCs. Unzip it, open a terminal in that folder and type:

```sh
cd Linux
chmod +x PhasmoServer
./PhasmoServer
```

Done. Leave the terminal open while you play; press `Ctrl+C` to stop the server.

<details>
<summary>Start it by itself when the PC starts</summary>

1. In the `Linux` folder, give the server its own user and folder:

   ```sh
   sudo useradd --system --create-home --home-dir /opt/phasmo phasmo
   sudo cp PhasmoServer /opt/phasmo/
   sudo chown -R phasmo: /opt/phasmo
   ```

2. Save this as `/etc/systemd/system/phasmo.service`:

   ```ini
   [Unit]
   Description=Phasmophobia private server
   After=network-online.target
   Wants=network-online.target

   [Service]
   User=phasmo
   ExecStart=/opt/phasmo/PhasmoServer
   Restart=on-failure
   RestartSec=10

   [Install]
   WantedBy=multi-user.target
   ```

3. Start it, and see what it says:

   ```sh
   sudo systemctl daemon-reload
   sudo systemctl enable --now phasmo
   journalctl -u phasmo -f
   ```

</details>

## Let friends join

The server window shows an **invite** for everyone. Copy the whole line and send it to your friends. They click **Change**
next to **Server** in the launcher, paste it and click **Save**. The password is already in it.

| Who | Invite that starts with |
|---|---|
| You, on the PC with the server | `127.0.0.1:16311` |
| Friends in the same house | the server PC's local address, such as `192.168.1.20:16311` |
| Friends somewhere else | your public address, such as `203.0.113.5:16311` |

For **friends somewhere else**, do this once:

1. Open your router's settings and find **port forwarding**.
2. Forward port **16311**, both **TCP and UDP**, to the server PC's local address.
3. Look up your public address in the router (often called "WAN IP") and put it in `.env` behind `PUBLIC_ADDRESS=`. After a restart it is in
   the invite.

Everyone needs the same game version and the same mods, and has to own the game on Steam.

> Anyone with the invite can join and upload maps with pictures, so only give it to people you trust. To keep somebody out, change the
> password and send everyone else the new invite.

### What is protected

- Everything between the players and the server is encrypted, voice too. The server passes voice on, so the person who runs
  it could listen in.
- An invite looks like `address:16311#password.code`. With the code, the mods know your real server from a fake one. Without
  it, they remember the first server they reach.
- If you delete `server.pfx`, the code changes and everyone needs a new invite.

## Compatibility

| What | Works |
|---|---|
| Game | Phasmophobia **0.21.1.0** on Steam, with the mods. Not without mods |
| Windows | Yes, 64-bit |
| Linux | Made for 64-bit Intel and AMD, the ready-made program is not tested yet |
| Pelican | Yes |
| Docker | Made for it, not tested yet |

**Which mods go with which server?** These are the versions of the whole package, which the launcher shows.

| Server | Mods 0.9.1 | Mods 0.9.2 |
|---|---|---|
| **0.9.3** (not a download yet, [build it yourself](#build-it-yourself)) | Only without a password | Yes |
| **0.9.2** | Only without a password | Yes |
| **0.9.1** | Yes | No, the server needs an update |

**What can each server do?**

| | 0.9.1 | 0.9.2 | 0.9.3 |
|---|---|---|---|
| Lobbies and matches | Yes | Yes | Yes |
| Voice chat | Yes | Yes | Yes |
| Share custom maps | Yes | Yes | Yes |
| Password, invites, encrypted game and voice | No | Yes | Yes |
| Pictures of custom maps | No | No | Yes, with Map Maker 0.10.1 or newer |

**Mods**

| Mod | On this server |
|---|---|
| Private Server | Everyone needs it: it connects the game to your server |
| Map Maker | Works. The server keeps the maps, and players get them by themselves |
| The other mods in Phasmophobia Mods | Work. Everyone needs the same versions |
| Mods from somebody else | Not tested |

## Problems

| Problem | Try this |
|---|---|
| "Port 16311 is already in use" | The server is probably already running. Close it, or choose another port in `.env` |
| "Can't write in the server's folder" | Move it to a folder of your own, not Program Files |
| Friends at home can't join | Allow port 16311, TCP and UDP, in the server PC's firewall. On Linux with ufw: `sudo ufw allow 16311` |
| Friends somewhere else can't join | Check the port forwarding, and if your public address changed. Still nothing? Ask your internet provider if you have a public address of your own |
| "Wrong password" | Copy the whole invite again, also the part after `#` |
| "Another server" | Did the host reinstall the server or delete `server.pfx`? Ask for the new invite. If not, don't connect |
| "The server needs an update" | The host has to install the newest server |
| No voice chat | Check that **UDP** is forwarded too |

## Settings and updates

- **Settings:** the password, address and port are in `.env`, next to the program after the first start. Open it with Notepad
  and restart the server after a change. On Linux, files that start with a dot are hidden: `nano .env` opens it.
- **Never share `.env` or the `data` folder.** They hold your password and the server's private key.
  [`.env.example`](.env.example) shows what can be in it.
- **Update:** stop the server and replace only the program. Keep the `data` folder and `.env`: they have your maps
  with their pictures, badges and settings.
- **Pictures of custom maps:** everyone sees them from server 0.9.3 on. A map has at most three, and all pictures together take at
  most 512 MB. To take a map or a picture off yourself, delete its `.phasmap` or `.jpg` in `data/maps`.
- **From 0.9.1:** your port and address move from `settings.txt` to `.env` by themselves. There is no password until you fill one
  in behind `SERVER_PASSWORD=`. First let everyone update their mods: older ones can't join a server with a password.

## Docker and Pelican

A normal PC doesn't need this. With Docker, run this in the folder with the code:

```sh
docker build -t phasmo-server .
docker run -d -p 16311:16311 -p 16311:16311/udp -e PUBLIC_ADDRESS=your.domain -v phasmo-data:/data phasmo-server
```

The server makes a `.env` with a random password in its data folder: `docker exec` and `cat /data/.env` show it. Or give your own
with `-e SERVER_PASSWORD=...` or `--env-file .env`. The log shows the server code, for the invite `address:port#password.code`.

For Pelican, import `egg-phasmophobia.json` under **Admin > Eggs > Import** and give the server one port, open for TCP and UDP.
The password is in `.env`, under **Files**.

## Build it yourself

On Windows, install the .NET 10 SDK and run:

```bat
build.cmd
```

Both programs, for Windows and Linux, are then in the folder `dist`.

---

Unofficial fan project, not supported by the developers of the game. Use it at your own risk. The mods are a separate download: [Phasmophobia Mods](https://github.com/Trollmeneerr/Phasmophobia-Mods/releases).
