#!/bin/sh
# Stand-in for yt-dlp in the integration run. The video id (last argument) picks the behaviour.
# Prints what the plugin's resolve asks for: duration, title, live status, codecs, then URLs.
LOG=/stub/calls.log
for a in "$@"; do last="$a"; done
if [ "$1" = "--version" ]; then echo "2026.12.01"; exit 0; fi
id="${last##*v=}"
echo "$(date +%H:%M:%S) call id=$id" >> "$LOG"
BASE="http://mediahost:18199"
ok() { echo "$1"; echo "\"$2\""; echo "\"${5:-not_live}\""; echo "\"${6:-avc1.640028}\""; echo "\"${7:-mp4a.40.2}\""; echo "$BASE/$3"; [ -n "$4" ] && echo "$BASE/$4"; }
case "$id" in
  normal*)  ok 60 "Normal adaptive trailer" f/video.mp4 f/audio.m4a;;
  gopvar*)  ok 60 "Irregular GOP trailer" slow/600/gop.mp4 f/audio.m4a;;
  slowok*)  ok 60 "Slow but alive" slow/1500/video.mp4 f/audio.m4a;;
  stall*)   ok 60 "Stalls after first segments" stall/700000/video.mp4 f/audio.m4a;;
  long*)    ok 36000 "Ten hour video" slow/2600/video.mp4 f/audio.m4a;;
  live*)    ok 0 "Live stream" slow/2600/video.mp4 f/audio.m4a is_live;;
  vp9*)     ok 20 "VP9 Opus muxed" f/vp9opus.webm "" not_live vp09.00.10.08 opus;;
  sleep*)   sleep 25; ok 60 "Slept" f/video.mp4 f/audio.m4a;;
  bot*)     echo "ERROR: [youtube] $id: Sign in to confirm you’re not a bot. Use --cookies-from-browser or --cookies for the authentication." >&2; exit 1;;
  gone*)    echo "ERROR: [youtube] $id: Video unavailable. This video has been removed by the uploader" >&2; exit 1;;
  *)        echo "ERROR: [youtube] $id: Video unavailable" >&2; exit 1;;
esac
