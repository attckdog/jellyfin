#!/bin/bash
# Checks that an existing 12.4 data folder keeps working after switching to the new images.
# Expects the images test:official and test:linuxserver.
set -euo pipefail

VERSION=12.4
trap 'docker rm -f jf >/dev/null 2>&1 || true' EXIT

start() { # image, config volume
    docker rm -f jf >/dev/null 2>&1 || true
    docker run -d --name jf -p 8096:8096 -e PUID=99 -e PGID=100 -v "$2:/config" "$1" >/dev/null
    for _ in $(seq 60); do
        if [ "$(curl -s -m 2 http://localhost:8096/health || true)" = Healthy ]; then return; fi
        sleep 1
    done
    docker logs jf | tail -50
    echo "FAIL $1 did not start"; exit 1
}

request() { # method, path, body
    curl -sf -m 20 -X "$1" "http://localhost:8096$2" -H 'Content-Type: application/json' \
        -H "Authorization: MediaBrowser Client=\"test\", Device=\"test\", DeviceId=\"test\", Version=\"1\"${TOKEN:+, Token=\"$TOKEN\"}" \
        ${3:+-d "$3"}
}

login() {
    TOKEN=''
    TOKEN=$(request POST /Users/AuthenticateByName '{"Username":"admin","Pw":"pw"}' | jq -r .AccessToken)
}

check() { # original image, new image
    local volume="jf-$RANDOM"
    TOKEN=''
    start "$1" "$volume"
    request GET /Startup/User >/dev/null
    request POST /Startup/User '{"Name":"admin","Password":"pw"}'
    request POST /Startup/Complete
    local id
    id=$(request GET /System/Info/Public | jq -r .Id)
    docker stop -t 30 jf >/dev/null

    start "$2" "$volume"
    login
    [ "$(request GET /System/Info/Public | jq -r .Id)" = "$id" ]
    [ "$(request GET /Federation/Peers | jq length)" = 0 ]
    curl -sf http://localhost:8096/web/ | grep -qi jellyfin
    docker stop -t 30 jf >/dev/null

    # Going back has to work as well
    start "$1" "$volume"
    login
    docker rm -f jf >/dev/null
    docker volume rm "$volume" >/dev/null
    echo "PASS $2"
}

check "jellyfin/jellyfin:$VERSION" test:official
check "linuxserver/jellyfin:version-${VERSION}ubu2604" test:linuxserver
