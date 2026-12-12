---
name: plekt-local-stack
description: Start or stop the Plekt local development server together with its four named Saltbox media containers when the user asks for a local server lifecycle action.
---

# Plekt Local Stack

Use this skill when the user explicitly asks to start or stop the local Plekt server in
`C:\Github\plekt`. A lifecycle action covers the local Node server and these four Docker
containers on the Saltbox host:

- `plexfin` (the user confirmed this is the correct Plex container; do not substitute
  `plexplembfin`)
- `jellyfinplembfin`
- `embyplembfin`
- `seerrplembfin`

The containers are on Saltbox at `192.168.1.213`, reached from this PC with the SSH alias
`saltbox`. Do not use local Docker Desktop for these containers. The Saltbox repo documents the
SSH alias and a historical no-touch rule; the user's explicit start/stop requests authorize
lifecycle actions for these four names only. This does not authorize changing their Compose
configuration, touching the Saltbox `plembfin` container, acting on `plexplembfin`, or managing
any other Saltbox service.

## Start

1. Connect with `ssh -o BatchMode=yes saltbox`. Check that each exact container exists and read
   its state. If a container is stopped, run `docker start` for that container. Leave any already
   running container alone; do not restart it.
2. Wait for all four containers to finish starting before launching local Plekt. Use Docker
   health status when available; otherwise check each service using its configured endpoint or
   startup logs. Do not guess ports. If any container is unavailable or still starting, leave the
   local server stopped and report which dependency needs attention.
3. Start the local app last from `C:\Github\plekt` with
   `node scripts/restart-server.js --if-down`. This reuses a responding local server and starts
   one only if `/api/ping` is down.
4. Verify the four Saltbox containers are ready and local
   `http://127.0.0.1:5056/api/ping` responds successfully.

If SSH fails, Docker is unavailable, a target name is missing, a start fails, or readiness cannot
be confirmed, do not launch local Plekt before its dependencies. Report the exact failure.
Never create or recreate containers as a fallback.

## Stop

1. Identify the process listening on local port `5056`. Confirm its command line belongs to this
   checkout's Plekt server before stopping its process tree. Do not kill an unrelated listener.
2. On Saltbox, inspect only the four named containers and run `docker stop` for those currently
   running. Do not stop other services.
3. Verify the local Plekt listener is gone and the four named containers are stopped.

If stopping one side fails, continue with the other side and report the partial result. Do not
stop Saltbox's `plembfin` app container as part of this workflow.
