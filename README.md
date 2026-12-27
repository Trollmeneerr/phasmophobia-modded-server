# Phasmophobia Modded Server

Play modded Phasmophobia with your friends on your own server. It runs on a normal PC, which can be your gaming PC.
You don't need to install anything else.

**[Windows](#windows)** · **[Linux](#linux)** · **[Let friends join](#let-friends-join)** · **[Problems](#problems)**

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

Everyone types the server's address in the launcher: click **Change** next to **Server**. The server window shows the
addresses.

| Who | Address |
|---|---|
| You, on the PC with the server | `127.0.0.1:16311` |
| Friends in the same house | the server PC's local address, such as `192.168.1.20:16311` |
| Friends somewhere else | your public address, such as `203.0.113.5:16311` |

For **friends somewhere else**, do this once:

1. Open your router's settings and find **port forwarding**.
2. Forward port **16311**, both **TCP and UDP**, to the server PC's local address.
3. Look up your public address in the router (often called "WAN IP") and send it to your friends with `:16311` behind it.

Everyone needs the same game version and the same mods, and has to own the game on Steam.

> There is no password. Anyone with the address can join and upload maps, so only share it with people you trust.

## Problems

| Problem | Try this |
|---|---|
| "Port 16311 is already in use" | The server is probably already running. Close it, or choose another port in `settings.txt` |
| "Can't write in the server's folder" | Move it to a folder of your own, not Program Files |
| Friends at home can't join | Allow port 16311, TCP and UDP, in the server PC's firewall. On Linux with ufw: `sudo ufw allow 16311` |
| Friends somewhere else can't join | Check the port forwarding, and if your public address changed. Still nothing? Ask your internet provider if you have a public address of your own |
| No voice chat | Check that **UDP** is forwarded too |

## Settings and updates

- **Settings:** `settings.txt`, next to the program after the first start. Restart the server after a change.
- **Update:** stop the server and replace only the program. Keep the `data` folder and `settings.txt`: they have your
  maps, badges and settings.

## Docker and Pelican

A normal PC doesn't need this. With Docker, run this in the folder with the code:

```sh
docker build -t phasmo-server .
docker run -d -p 16311:16311 -p 16311:16311/udp -e PUBLIC_ADDRESS=your.domain -v phasmo-data:/data phasmo-server
```

For Pelican, import `egg-phasmophobia.json` under **Admin > Eggs > Import** and give the server one port, open for TCP and UDP.

## Build it yourself

On Windows, install the .NET 10 SDK and run:

```bat
build.cmd
```

Both programs, for Windows and Linux, are then in the folder `dist`.

---

Unofficial fan project, not supported by the developers of the game. Use it at your own risk. The mods are a separate download: [Phasmophobia Modded](https://github.com/Trollmeneerr/phasmophobia-modded/releases).
