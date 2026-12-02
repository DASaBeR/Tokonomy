#!/usr/bin/env bash
# Uploaded to /opt/p8/with-keyring.sh in every container that runs agy.
# agy keeps its Antigravity login in the OS keyring (Secret Service over D-Bus). A container has neither, so start a
# D-Bus session and an unlocked blank-password keyring first; the keyring files come from the host-side state folder
# (see export-agy-state.sh). Then run the real command.
export XDG_RUNTIME_DIR=/tmp/runtime-root
mkdir -p "$XDG_RUNTIME_DIR" && chmod 700 "$XDG_RUNTIME_DIR"
eval "$(dbus-launch --sh-syntax)"
export DBUS_SESSION_BUS_ADDRESS DBUS_SESSION_BUS_PID
eval "$(printf '\n' | gnome-keyring-daemon --login 2>/dev/null)"
eval "$(gnome-keyring-daemon --start --components=secrets 2>/dev/null)"
export GNOME_KEYRING_CONTROL SSH_AUTH_SOCK
exec "$@"
