#!/bin/sh
# The image runs as 1000:1000 (or the user: given in compose) and starts Krakarr directly. Started as root (user: "0:0"),
# it works the linuxserver.io way instead: it chowns /config and drops to PUID:PGID, so files get that owner.
set -e

# Whether PUID/PGID were given, before the defaults fill them in: they only matter when starting as root.
PUID_SET="${PUID:+yes}${PGID:+yes}"
PUID="${PUID:-1000}"
PGID="${PGID:-1000}"
umask "${UMASK:-002}"

# Only /config and /data are handed to PUID. /app stays root-owned and read-only (the Dockerfile checks it): never chown it.
# Needs only the CHOWN, SETUID and SETGID capabilities, so the container can run with cap_drop: [ALL] plus those three.
if [ "$(id -u)" = "0" ]; then
    mkdir -p /config /data/downloads
    chown -R "$PUID:$PGID" /config
    # Only fix top-level dirs; never recurse into potentially huge media trees.
    chown "$PUID:$PGID" /data /data/downloads 2>/dev/null || true
    export HOME=/config
    # GPUs passed in for re-encoding (/dev/dri, NVIDIA, V4L2, Rockchip): PUID joins the groups that own them, since
    # setpriv drops the groups compose's group_add gives root. A device owned by group root is left alone (joining root's
    # group would give far more than the device); make it readable for PUID on the host instead.
    gids=""
    for dev in /dev/dri/* /dev/nvidia* /dev/video* /dev/mpp_service; do
        [ -e "$dev" ] || continue
        gid="$(stat -c %g "$dev")"
        if [ "$gid" = "0" ]; then
            echo "krakarr: $dev belongs to group root; PUID $PUID may not be able to use it for re-encoding" >&2
            continue
        fi
        case ",$gids," in *",$gid,"*) ;; *) gids="${gids:+$gids,}$gid" ;; esac
    done
    if [ -n "$gids" ]; then
        exec setpriv --reuid="$PUID" --regid="$PGID" --groups="$gids" dotnet /app/Krakarr.Host.dll "$@"
    fi
    exec setpriv --reuid="$PUID" --regid="$PGID" --clear-groups dotnet /app/Krakarr.Host.dll "$@"
fi

# Not root (the default: the image runs as 1000:1000, or whatever user: says). PUID/PGID can't be applied without root.
uid="$(id -u)"
gid="$(id -g)"
if [ -n "$PUID_SET" ] && { [ "$PUID" != "$uid" ] || [ "$PGID" != "$gid" ]; }; then
    echo "krakarr: running as $uid:$gid; PUID=$PUID/PGID=$PGID only apply when the container starts as root." >&2
    echo "krakarr: set user: \"$PUID:$PGID\" in compose (docker run --user $PUID:$PGID) to run as that user instead." >&2
fi
# Files left by another user (an older image that ran as PUID, a copy made as root) break things later in confusing ways:
# the sign-in keys are only readable by their owner, so logging in fails. Say so now, with the fix.
blocked="$(find /config -xdev \( ! -readable -o ! -writable \) -print 2>/dev/null | head -n 5)"
if [ -n "$blocked" ]; then
    owner="$(stat -c %u:%g "$(echo "$blocked" | head -n 1)")"
    echo "krakarr: some of /config can't be read or written by $uid:$gid (Krakarr's user); signing in and saving will fail:" >&2
    echo "$blocked" | sed 's/^/krakarr:   /' >&2
    echo "krakarr: run as their owner (user: \"$owner\" in compose, docker run --user $owner)," >&2
    echo "krakarr: or give the folder mounted at /config to this user on the host: chown -R $uid:$gid <the folder>." >&2
fi
exec dotnet /app/Krakarr.Host.dll "$@"
