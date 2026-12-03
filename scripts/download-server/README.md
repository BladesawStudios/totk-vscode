# Download server sync

Keeps https://downloads.tkvsc.dev/tkvsc/ up to date with GitHub releases. The server checks GitHub every 5 minutes;
when a new stable release is out it downloads the four VSIXs next to the older ones and points the
`/tkvsc/latest/...` redirects in `.htaccess` at them. Betas are skipped, because GitHub's "latest release" never is one.
Nothing needs to be opened on the router and GitHub holds no login for the server.

## Install (once, on the server)

Copy this folder to the server, then from inside it:

```sh
sudo install -m 755 sync-downloads.sh /usr/local/bin/tkvsc-downloads-sync
sudo install -m 644 tkvsc-downloads-sync.env /etc/default/tkvsc-downloads-sync
sudo install -m 644 tkvsc-downloads-sync.service tkvsc-downloads-sync.timer /etc/systemd/system/
```

1. Edit `/etc/default/tkvsc-downloads-sync`: set `DOWNLOAD_DIR` and `HTACCESS` to this server's paths.
2. In `/etc/systemd/system/tkvsc-downloads-sync.service`, set `User=` to the account that owns those files.
3. Run it once by hand and check the log:

   ```sh
   sudo systemctl daemon-reload
   sudo systemctl start tkvsc-downloads-sync.service
   journalctl -u tkvsc-downloads-sync.service -n 20
   ```

   When the server already has the latest release it prints nothing and changes nothing.
4. Turn on the timer: `sudo systemctl enable --now tkvsc-downloads-sync.timer`
