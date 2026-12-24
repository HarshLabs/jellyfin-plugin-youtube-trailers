#!/bin/bash
# usage: cfg.sh <port> Key=Value [Key=Value...]   (values parsed as JSON when possible)
P=$1; shift; . ~/plugin-review/trailers/tok.$P
H="Authorization: MediaBrowser Token=\"$ADM\""; ID=00e99003cf354a65bf4435104dfeb76a
curl -s $B/Plugins/$ID/Configuration -H "$H" > /tmp/ytt-cfg.$P.json
python3 - "$@" <<PY > /tmp/ytt-cfg.$P.new.json
import json,sys
c=json.load(open('/tmp/ytt-cfg.$P.json'))
for kv in sys.argv[1:]:
    k,v=kv.split('=',1)
    try: v=json.loads(v)
    except Exception: pass
    c[k]=v
print(json.dumps(c))
PY
curl -s -X POST $B/Plugins/$ID/Configuration -H "$H" -H 'Content-Type: application/json' --data-binary @/tmp/ytt-cfg.$P.new.json -o /dev/null -w "cfg-post %{http_code}\n"
