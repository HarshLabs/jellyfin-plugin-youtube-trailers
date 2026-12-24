#!/bin/bash
# login.sh <port>   signs the two rig accounts in again and rewrites tok.<port> (for a server set up earlier)
P=$1; B=http://localhost:$P
tok() { curl -s -X POST $B/Users/AuthenticateByName -H "Authorization: MediaBrowser Client=\"plugrev\", Device=\"$1\", DeviceId=\"plugrev-$1\", Version=\"1\"" -H 'Content-Type: application/json' -d "{\"Username\":\"$2\",\"Pw\":\"$3\"}" | python3 -c 'import sys,json;print(json.load(sys.stdin)["AccessToken"])'; }
printf 'ADM=%s\nUSR=%s\nB=%s\n' "$(tok rig rigadmin rigpass1)" "$(tok rig2 riguser rigpass2)" "$B" > tok.$P
