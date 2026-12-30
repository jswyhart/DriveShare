#!/bin/sh
# Attaches drives shared by DriveShare to this Linux machine (needs the open-iscsi package).
#   sudo ./connect-linux.sh 192.168.1.20                 attach every shared drive
#   sudo ./connect-linux.sh 192.168.1.20 'password'      when the server has a password
#   sudo ./connect-linux.sh --disconnect                 detach them again
set -eu
PREFIX="iqn.2026-12.local.driveshare:"

if [ "${1:-}" = "--disconnect" ]; then
    iscsiadm -m session 2>/dev/null | awk '{print $4}' | grep "^$PREFIX" | while read -r iqn; do
        iscsiadm -m node -T "$iqn" --logout
    done
    exit 0
fi

SERVER="${1:?usage: $0 <server-address>[:port] [password]}"
PASSWORD="${2:-}"
case "$SERVER" in *:*) ;; *) SERVER="$SERVER:3260" ;; esac

iscsiadm -m discovery -t sendtargets -p "$SERVER" | awk '{print $2}' | grep "^$PREFIX" | while read -r iqn; do
    if [ -n "$PASSWORD" ]; then
        iscsiadm -m node -T "$iqn" -p "$SERVER" -o update -n node.session.auth.authmethod -v CHAP
        iscsiadm -m node -T "$iqn" -p "$SERVER" -o update -n node.session.auth.username -v driveshare
        iscsiadm -m node -T "$iqn" -p "$SERVER" -o update -n node.session.auth.password -v "$PASSWORD"
    fi
    iscsiadm -m node -T "$iqn" -p "$SERVER" --login
done
echo "Attached. Optical drives appear as /dev/sr*, floppies as /dev/sd* (see: lsblk -S)."
