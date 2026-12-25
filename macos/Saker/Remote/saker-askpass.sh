#!/bin/sh
# ssh runs this when it needs the password (SSH_ASKPASS). Saker passes it through a private pipe, so it is never in a
# command line, an environment variable or a file.
IFS= read -r answer < "$SAKER_ASKPASS_PIPE" && printf '%s\n' "$answer"
