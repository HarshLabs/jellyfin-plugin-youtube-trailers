# Integration run

`run.sh` checks the plugin inside a real Jellyfin, with `ytdlp-stub.sh` standing in for
yt-dlp and `srv.py` (a Range-capable server with slow and stalling modes) standing in for
YouTube's CDN. No request goes to YouTube. Each check prints PASS or FAIL; against the
released 1.2.6.0 the checks for the defects fixed in 1.3.0.0 fail, which is the point.

Needs: Docker, a `jellyfin/jellyfin` image, the plugin folder under the container's
`/config/plugins`, test media (`video.mp4`, `audio.m4a`, `gop.mp4`, `vp9opus.webm`) served
by `srv.py` on the Docker bridge as `mediahost:18199`, Jellyfin started as a child process
of the container (`/jellyfin/jellyfin & echo $! > /tmp/jf.pid`) so a server stop can be
observed, an admin and a normal user (their tokens in `tok.<port>` as `ADM=`, `USR=`, `B=`),
and `cfg.sh` to change plugin settings through the API.
