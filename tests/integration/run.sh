#!/bin/bash
# Integration run against a real Jellyfin with the plugin installed (see README.md here).
#   run.sh <port> <container> <stub-dir>
# Jellyfin must run as a child process in the container (pid in /tmp/jf.pid), yt-dlp must be
# the stub in <stub-dir> (mounted at /stub), and tok.<port> must hold ADM= USR= B=.
# Prints one PASS/FAIL line per check and exits non-zero if any failed.
P=$1; C=$2; STUB=$3; . ./tok.$P
H="Authorization: MediaBrowser Token=\"$ADM\""; FAILS=0
check() { if [ "$2" = "$3" ]; then echo "PASS $1 ($2)"; else echo "FAIL $1: got '$2', want '$3'"; FAILS=$((FAILS+1)); fi; }
atmost() { if [ "$2" -le "$3" ] 2>/dev/null; then echo "PASS $1 ($2 <= $3)"; else echo "FAIL $1: got '$2', want <= $3"; FAILS=$((FAILS+1)); fi; }
code() { curl -s -m "${3:-60}" -o /dev/null -w "%{http_code}" $2 "$B$1"; }
procs() { docker exec $C sh -c 'n=0; for p in /proc/[0-9]*; do c=$(tr "\0" " " < $p/cmdline 2>/dev/null); case "$c" in '"$1"') n=$((n+1));; esac; done; echo $n'; }
FF='/usr/lib/jellyfin-ffmpeg/ffmpeg\ -loglevel*'; YT='/bin/sh\ /stub/ytdlp-stub.sh*'
cfg() { bash cfg.sh $P "$@" >/dev/null; }
calls() { grep -c "id=$1" $STUB/calls.log 2>/dev/null || true; }
admin() { curl -s -m 30 "$B/Trailers/admin/$1" -H "$H"; }
post() { curl -s -m 30 -o /dev/null -X POST "$B/Trailers/admin/$1" -H "$H" -H 'Content-Type: application/json' ${2:+-d "$2"}; }
jq() { python3 -c "import sys,json; d=json.load(sys.stdin); print($1)"; }
reset() { post jobs/cancel-all; post failures/clear; sleep 1; : > $STUB/calls.log; }

cfg YtDlpPath=/stub/ytdlp-stub.sh MaxConcurrentBuilds=4 Proxy= CacheDirectory= StallTimeoutSeconds=10 FailureCacheMinutes=10; reset

echo "== unchanged behaviour"
check "normal trailer builds" "$(code "/Trailers/normal00001/main.m3u8?ApiKey=$USR&complete=true")" 200
sleep 2
PL=$(curl -s "$B/Trailers/normal00001/main.m3u8?ApiKey=$USR")
check "finished playlist is VOD with ENDLIST" "$(echo "$PL" | grep -c 'PLAYLIST-TYPE:VOD\|EXT-X-ENDLIST')" 2
check "segments carry the caller's token" "$(echo "$PL" | grep -c "^seg0.m4s?ApiKey=$USR")" 1
check "segment range request" "$(curl -s -o /dev/null -w '%{http_code}' -H 'Range: bytes=0-99' "$B/Trailers/normal00001/seg1.m4s?ApiKey=$USR")" 206
check "no token: playlist" "$(code /Trailers/normal00001/main.m3u8)" 401
check "user token on admin route" "$(code "/Trailers/admin/stats?ApiKey=$USR")" 403
check "health is 200 for a HEAD (what the apps send)" "$(curl -s -o /dev/null -w '%{http_code}' -I "$B/Trailers/health?ApiKey=$USR&api_key=$USR")" 200
check "health status literal" "$(curl -s "$B/Trailers/health?ApiKey=$USR" | jq 'd["status"]')" ready

echo "== B18 complete=1"
check "complete=1 accepted" "$(code "/Trailers/normal00001/main.m3u8?ApiKey=$USR&complete=1")" 200

echo "== B17 trailing newline in the id"
code "/Trailers/abcdefghijk%0A/main.m3u8?ApiKey=$USR" >/dev/null
check "no yt-dlp call for an id with a newline" "$(calls abcdefghijk)" 0

echo "== B7 damaged bundle"
docker exec $C rm /cache/youtube-trailers/normal00001/seg3.m4s
check "missing segment answers 404" "$(code "/Trailers/normal00001/seg3.m4s?ApiKey=$USR")" 404
sleep 32   # nobody is playing it any more
code "/Trailers/normal00001/main.m3u8?ApiKey=$USR&complete=true" >/dev/null; sleep 2
check "damaged bundle was rebuilt" "$(code "/Trailers/normal00001/seg3.m4s?ApiKey=$USR")" 200

echo "== B9 unplayable codecs, B4 length and live"
post bundles/delete '{"VideoIds":["vp9opus0001","long0000001","live0000001"]}'   # an earlier version may have cached them; cached bundles are never invalidated
check "VP9/Opus refused" "$(code "/Trailers/vp9opus0001/main.m3u8?ApiKey=$USR")" 404
check "ten-hour video refused" "$(code "/Trailers/long0000001/main.m3u8?ApiKey=$USR" "" 25)" 404
check "live stream refused" "$(code "/Trailers/live0000001/main.m3u8?ApiKey=$USR" "" 25)" 404
post jobs/cancel-all

echo "== B4 resolves are bounded (25 prewarms from a non-admin)"
for i in $(seq 10 34); do curl -s -o /dev/null -X POST "$B/Trailers/sleep0000$i/prewarm?ApiKey=$USR" & done; wait; sleep 4
atmost "yt-dlp processes at once" "$(procs "$YT")" 6
check "all 25 are queued, none dropped" "$(admin jobs | jq 'len(d["Active"])')" 25
post jobs/cancel-all; sleep 3

echo "== B16 a viewer does not wait behind a background build"
cfg MaxConcurrentBuilds=1
curl -s -o /dev/null -X POST "$B/Trailers/gopvar00002/prewarm?ApiKey=$USR"; sleep 5   # a slow background build now holds the only slot
S=$(date +%s); check "viewer's trailer while the only slot is busy" "$(code "/Trailers/normal00002/main.m3u8?ApiKey=$ADM" "" 20)" 200; atmost "seconds the viewer waited" "$(( $(date +%s) - S ))" 6
post jobs/cancel-all; sleep 3

echo "== B2 slow is not stalled (real ffmpeg: video at 0.7x, audio fast, default 30 s stall)"
cfg MaxConcurrentBuilds=4 StallTimeoutSeconds=30
check "slow trailer starts" "$(code "/Trailers/slowok00001/main.m3u8?ApiKey=$USR" "" 40)" 200
sleep 95
check "slow build finished instead of being stopped" "$(admin bundles | jq 'len([b for b in d["Items"] if b["VideoId"]=="slowok00001" and b["Complete"]])')" 1
cfg StallTimeoutSeconds=10

echo "== B2 a source that goes quiet"
cfg MaxConcurrentBuilds=1
check "stalling trailer starts" "$(code "/Trailers/stall000001/main.m3u8?ApiKey=$USR" "" 30)" 200
curl -s -o /dev/null -X POST "$B/Trailers/normal00003/prewarm?ApiKey=$USR"
sleep 45
check "stalled build is gone after 45 s" "$(admin jobs | jq 'len([j for j in d["Active"] if j["VideoId"]=="stall000001"])')" 0
check "the build queued behind it finished" "$(admin bundles | jq 'len([b for b in d["Items"] if b["VideoId"]=="normal00003" and b["Complete"]])')" 1
atmost "ffmpeg processes left" "$(procs "$FF")" 0
cfg MaxConcurrentBuilds=4; reset

echo "== B5 bot check"
IDS=$(python3 -c 'import json; print(json.dumps({"VideoIds":["bot%08d"%i for i in range(30)]}))')
post prewarm/videos "$IDS"; sleep 15
atmost "yt-dlp calls for 30 bot-checked ids" "$(calls bot)" 8   # three different videos pause it; a few more may be in flight
check "health says paused" "$(curl -s "$B/Trailers/health?ApiKey=$USR" | jq 'd.get("state")')" paused
check "health is still 200" "$(code "/Trailers/health?ApiKey=$USR")" 200
check "cached trailer still plays during the pause" "$(code "/Trailers/normal00001/main.m3u8?ApiKey=$USR")" 200
S=$(date +%s%N); check "uncached trailer during the pause" "$(code "/Trailers/normal00009/main.m3u8?ApiKey=$USR")" 404; atmost "ms to that 404" "$(( ($(date +%s%N) - S) / 1000000 ))" 500
post jobs/cancel-all; post failures/clear
check "retry blocked videos ends the pause" "$(curl -s "$B/Trailers/health?ApiKey=$USR" | jq 'd.get("state")')" ready

echo "== B11 proxy credentials"
cfg 'Proxy=http://proxyuser:S3cretPw@127.0.0.1:9'
code "/Trailers/normal00004/main.m3u8?ApiKey=$USR" "" 40 >/dev/null; sleep 1
check "password in the failure log" "$(admin 'failures?limit=5' | grep -c S3cretPw)" 0
cfg Proxy=; reset

echo "== B1 custom cache directory"
docker exec $C sh -c 'rm -rf /cache/shared; mkdir -p /cache/shared/FamilyPhotos /cache/shared/backups2025 && echo k > /cache/shared/FamilyPhotos/a.jpg && echo k > /cache/shared/backups2025/db.bak && touch -d "90 days ago" /cache/shared/FamilyPhotos/a.jpg /cache/shared/backups2025/db.bak'
cfg CacheDirectory=/cache/shared
code "/Trailers/normal00005/main.m3u8?ApiKey=$USR&complete=true" >/dev/null; sleep 2
TID=$(curl -s $B/ScheduledTasks -H "$H" | jq '[t["Id"] for t in d if t["Key"]=="YouTubeTrailersPruneCache"][0]')
curl -s -X POST $B/ScheduledTasks/Running/$TID -H "$H" -o /dev/null; sleep 4; post clear
check "foreign folders left after prune and clear" "$(docker exec $C sh -c 'ls /cache/shared | grep -c "FamilyPhotos\|backups2025"')" 2
check "our bundle removed by clear" "$(docker exec $C sh -c 'ls /cache/shared | grep -c normal00005')" 0
cfg CacheDirectory=; reset

echo "== B6 restart and stop"
cfg MaxConcurrentBuilds=2 StallTimeoutSeconds=600
code "/Trailers/stall000002/main.m3u8?ApiKey=$USR" "" 30 >/dev/null
check "a build is running before the restart" "$(procs "$FF")" 1
curl -s -X POST $B/System/Restart -H "$H" -o /dev/null; sleep 12
for i in $(seq 1 40); do curl -s -m 3 $B/System/Info/Public | grep -q Version && break; sleep 3; done
check "no ffmpeg survives a dashboard Restart" "$(procs "$FF")" 0
cfg StallTimeoutSeconds=600
code "/Trailers/stall000003/main.m3u8?ApiKey=$USR" "" 30 >/dev/null
docker exec $C sh -c 'kill -TERM $(cat /tmp/jf.pid)'; sleep 8
check "no ffmpeg survives a server stop" "$(procs "$FF")" 0

echo; echo "FAILED CHECKS: $FAILS"; exit $FAILS
