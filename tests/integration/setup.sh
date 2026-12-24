#!/bin/bash
# usage: setup.sh <port>   -> writes tokens to ~/plugin-review/trailers/tok.<port>
P=$1; B=http://localhost:$P
AUTH='MediaBrowser Client="plugrev", Device="rig", DeviceId="plugrev-trailers", Version="1"'
curl -s -X POST $B/Startup/Configuration -H 'Content-Type: application/json' -d '{"UICulture":"en-US","MetadataCountryCode":"US","PreferredMetadataLanguage":"en"}' -o /dev/null -w "cfg %{http_code}\n"
curl -s $B/Startup/User -o /dev/null -w "user-get %{http_code}\n"
curl -s -X POST $B/Startup/User -H 'Content-Type: application/json' -d '{"Name":"rigadmin","Password":"rigpass1"}' -o /dev/null -w "user %{http_code}\n"
curl -s -X POST $B/Startup/Complete -o /dev/null -w "complete %{http_code}\n"
ADM=$(curl -s -X POST $B/Users/AuthenticateByName -H "Authorization: $AUTH" -H 'Content-Type: application/json' -d '{"Username":"rigadmin","Pw":"rigpass1"}' | python3 -c 'import sys,json;print(json.load(sys.stdin)["AccessToken"])')
curl -s -X POST $B/Users/New -H "Authorization: MediaBrowser Token=\"$ADM\"" -H 'Content-Type: application/json' -d '{"Name":"riguser","Password":"rigpass2"}' -o /dev/null -w "newuser %{http_code}\n"
USR=$(curl -s -X POST $B/Users/AuthenticateByName -H "Authorization: MediaBrowser Client=\"plugrev\", Device=\"rig2\", DeviceId=\"plugrev-trailers-u\", Version=\"1\"" -H 'Content-Type: application/json' -d '{"Username":"riguser","Pw":"rigpass2"}' | python3 -c 'import sys,json;print(json.load(sys.stdin)["AccessToken"])')
printf 'ADM=%s\nUSR=%s\nB=%s\n' "$ADM" "$USR" "$B" > ~/plugin-review/trailers/tok.$P
echo tokens saved: adm=${#ADM} usr=${#USR}
