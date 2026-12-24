# Changelog

**English** | [Português](docs/pt-BR/CHANGELOG.md)

All notable changes to Severino are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [0.9.0-rc.1] - 2026-12-23

A release candidate, to be tried before the final 0.9.0. The app offers the final one when it comes out.

### Added

- Route health also looks at the answers: three server errors in a row show the route as **Answering with error 500** instead of green. HTTP ports of services too.
- Routes can have a health path, like `/health`, in **Advanced**: Severino asks the target for it every 5 seconds, and the tray notice covers it.
- **Test an address**, in the menu of routes, services and DNS entries and in Settings › Maintenance: follows the name, the IP, the port, the certificate, the target and the answer, and says where it stops and what to do.
- **Previous versions**, in Settings › Maintenance: goes back to how routes, services and DNS entries were before a change, showing first what returns, leaves or changes.
- Target path has a field of its own, in **Advanced**, and shows in the list.
- Routes can send the target a Host written by hand, for an Ingress or a server that chooses the site by name. It sits with the other two choices, the target's and the original, in **Advanced › Host sent to the target**.
- Apps on a route that takes its path out get `X-Forwarded-Prefix`, which many frameworks use to build links.
- Request details show the redirects, cookies and HSTS as the app sent them, when Severino changed them.

### Changed

- Severino keeps the last 20 copies of its settings, and the last one of each day for two weeks. It kept 5, and the daily update check used one up.
- The browser no longer gets the HSTS an app sends: it would keep forcing HTTPS after you turn it off. A header rule can still send it.

### Fixed

- Editing a route no longer drops the path of its target, as in `http://localhost:3000/v1`.
- Redirects with the app's own address, like `http://localhost:3000/login`, keep the browser on the route, over HTTPS too. On a route that takes its path out, the path comes back.
- Cookies for `localhost` or another domain, which the browser refused, are now accepted, and their path follows the route's.
- Header rules for `X-Forwarded-*` work: they were overwritten.

## [0.8.0] - 2026-12-23

### Added

- WSL calls go through Severino: a small agent in the chosen distros brings them to Windows, in any networking mode. Web routes work there too, apps on Windows can be reached, HTTPS, rules and passwords apply, and the calls show up in Requests, marked **WSL**. Settings › WSL shows the agent, the active names and what was left out and why. While Severino is open, WSL does not shut the distro down for being idle.
- Importing remembers each source (Kubernetes context or Docker engine): environment, name forms and what to do with new services. New ones in the namespaces or Compose projects you import from are suggested in the Services tab, added on their own or ignored, as you choose.
- The import window lets you pick the Kubernetes and the Docker context, without changing the current one.
- Direct ports are tested before being offered: a Kubernetes service that does not answer from Windows goes by port-forward instead of being imported broken.
- Docker: stopped containers, replicas as one service, containers on the host network, engines on other machines, and the `service.project` name, which tells apart the `db` of two projects.
- Kubernetes Ingress: hosts with TLS go to the controller over HTTPS, and Traefik, HAProxy, Contour, Envoy and Kong are found too.
- Ports that look like HTTP can go through the proxy right at import.
- The import window has an environment field: imported services and Ingress routes go into it, and names only clash with items of the same environment or of none.
- The Services tab shows why a source could not be asked, and which services were not found there any more.
- A service with several ports says which of them is not answering.
- Request details show the address sent to the target, next to the one the browser asked for, and why a target did not answer.
- Requests shows a request as soon as it arrives: one that hangs says **waiting**, for how long and on which target, and an open SSE stream shows its status. A client that leaves before the answer shows as 499.
- HTTPS calls that fail before becoming a request show up in Requests with the reason: HTTPS off in the route or service, a name outside the CA, no route with that name, or a client that refused the certificate.
- Requests has a search box, a filter by status, and services in the filter by name, next to the routes. **See requests**, in the menu of a route or service, opens it already filtered.
- gRPC servers without TLS work behind a route with HTTPS and on service ports marked HTTP. Calls without TLS to such a port go straight to it, without rules.

### Changed

- The import window groups services by namespace or project, which can be folded and ticked at once, and filters what is already imported.
- Kubernetes changes are noticed as they happen, instead of every 30 seconds, and refreshing no longer depends on the current `kubectl` context.
- A stopped container is told apart from one that was removed, and services not found any more can be removed together.
- In WSL, services no longer go straight to their target through iptables rules; the agent replaces them. Building the installer now needs Go.
- Following Docker and Kubernetes, and keeping a port-forward running, no longer start a stopped WSL distro. Severino waits for it and says so.
- A service counts as answering only when every port of it does, not just the first.
- The 502 page tells apart a target that is down, one whose HTTPS failed and one that does not speak HTTP.
- When another program holds a service's port, the message says the name may answer straight from it, without Severino.
- The route form also suggests a service for MQTT, STOMP and RabbitMQ's TLS port.

### Fixed

- The path of a request reaches the target as it was written. An encoded slash (`%2F`) arrived as `%252F`, so RabbitMQ's dashboard answered 404 when opening queues and exchanges; `%2B` and `%3A` were changed too.
- WebSocket and SSE connections with no traffic for 10 minutes were closed. The limit now covers only the wait for the target's answer to start.
- The Requests filter of a wildcard route matched nothing.
- An HTTPS call to a service port marked HTTP, with HTTPS off in the service, got an answer that no client understands. The connection now ends at once.
- Apps with Basic Auth of their own could not be used behind a route with Basic Auth. In the browser, the route's password now opens a session and leaves the header to the app.
- Switching the environment could leave the DNS entries of the previous one in the hosts file, and took up to 15 seconds to change the routes.
- A block of the hosts file changed or removed by another program is noticed and written again.
- A Kubernetes service that changed from NodePort to ClusterIP lost its ports on refresh. It now goes through a port-forward, and importing it again switches it back once it has a direct port.
- Containers that changed while Severino was closed, or while Docker was down, kept the old ports until the next Docker event.
- A port-forwarded service showed as answering even when its pod did not.
- A port-forward or a `docker events` left behind when Severino was killed is now ended, instead of holding the local ports.
- Taking one WSL distro out of the chosen ones could remove the rules of the others.
- Some messages from the Helper, the port-forward and the WSL script were in Portuguese in the English app.

## [0.7.1] - 2026-10-13

### Fixed

- The service editor warned that a one-label name, like `pedidos`, was outside the CA even when the CA covered it.

## [0.7.0] - 2026-10-13

### Added

- HTTP ports in services: a port marked **HTTP** goes through the proxy and gets HTTPS from the local CA (`https://name` answers for the main HTTP port, and each HTTP port takes TLS on its own number), the route rules, and its requests with details in Requests. The app's Host still reaches the destination. Docker and Kubernetes refreshes keep the marks. In WSL the ports still go straight to the destination.
- Clicking a service's name opens it in the browser, like a route; with several web ports, a menu lists them, and the card's ⋯ menu has **Open in browser**. Database and queue ports are left out.
- Security for routes, in the route editor: open, Severino's password page (a session cookie until the browser closes, 12 hours at most), Basic Auth, or a required header like `X-Api-Key`. Only hashes of the password and of the key are kept. The route's card shows the mode, and folder routes are covered too.

### Changed

- Address, host and port fields take out what comes with a copied address, when it is pasted or when the field is left: `http://` in front, a path, a `:` left after an IP, a port with its colon. A port that came with the host goes to the port field, and `https://` picks HTTPS.

## [0.6.0] - 2026-10-13

### Added

- Request details: clicking a line in Requests opens its headers, sizes, where it went and, with **Capture bodies** on, the first 64 KB of each text body. **Copy as curl** (PowerShell or bash), **Repeat** and **Export HAR**.
- Health notices: routes and services with **Tell me when it stops answering** get a tray notice after 15 seconds without an answer, and another when they are back. Clicking it opens the tab. Settings › General turns them all off.
- Route rules, in the route editor's **Rules**: allow CORS (Severino answers the preflight), set or remove headers both ways, wait before forwarding, and fail on purpose with 429, 500, 502, 503 or 504 in part of the requests. Each rule on shows as a badge on the route's card.
- A folder as a route's target: Severino serves its files itself, with index.html, no cache and, for single-page apps, unknown pages sent to index.html. Path routes, HTTPS and the route rules work with folders too.
- Environments: routes, services and DNS entries can belong to one, like `producao` or `staging`, and the same name can live in several. Only the active environment counts (with the items of none); the status bar and the tray switch it, and hosts, proxy, services and WSL follow at once. `Get-SeverinoEnvironment` and `Set-SeverinoEnvironment` in PowerShell.
- Project files: a `severino.json` in a repository declares a project's routes, services and DNS entries. Drop it on the window, open it in Settings › Projects or run `Import-SeverinoProject`; a preview shows what comes in, changes and leaves before anything is applied, and applying again touches only the project's items. **Save as project…** on a route group, or `Export-SeverinoProject`, writes one.
- The local CA trusted in WSL: Settings › WSL installs it in the chosen distros (update-ca-certificates or update-ca-trust, and NODE_EXTRA_CA_CERTS for Node), follows reissues, and takes it out when turned off, when the CA goes, and with Clean up everything and the uninstaller.

### Changed

- Clicking the new version notice in the tray opens the window.
- Backup files are now version 3; older versions of Severino do not read them.

### Fixed

- The editors (route, service, DNS entry) and the first-run wizard sometimes opened blank, with only the frame and the text cursor.

## [0.5.1] - 2026-10-11

### Fixed

- "Exit" in the tray left the menu frozen on screen and the process running.
- The DNS tab has less text: shorter section hints, a compact empty state, the reload by its section title and no repeated "outside Severino" badge on each line.
- The scroll bar of the lists no longer covers the cards' buttons.

## [0.5.0] - 2026-10-10

First published version.

### Added

- Routes: a domain, like `meuapp.sev`, leads to a local app through a reverse proxy that only listens on `127.0.0.1` and `::1`, with the name written in a block of its own in the hosts file.
- Path routes: `meuapp.sev/api` goes to a different target than the rest of the domain, optionally stripping the path before forwarding.
- Wildcard routes: `*.meuapp.sev` answers any name below it, resolved by a DNS server of the helper service on `127.53.0.1` and Windows NRPT rules.
- Route groups, with a switch that turns the whole group on or off and a menu to rename or ungroup it.
- HTTPS from a local ECDSA P-256 certificate authority, with Name Constraints limited to the routes' domains, its key protected by DPAPI and installed for the current user only.
- HTTP to HTTPS redirect with 307, never 301 nor HSTS.
- Services: names that lead straight to a port, over any protocol (Postgres, Redis, gRPC), each on a loopback address of its own.
- Service import from Kubernetes (NodePort, ClusterIP through a managed `kubectl port-forward`, Ingress hosts as routes) and from Docker containers, on Windows or in a WSL distro.
- Imported services are followed: Docker events and a Kubernetes check every 30 seconds fix ports on their own.
- Apps in WSL call the services by name, in the chosen distros.
- DNS tab: entries that lead a name straight to an IP and stay with the app closed. Private IPs go in right away; a public IP or a wildcard asks for a Windows administrator confirmation.
- Hosts lines that are not Severino's show up marked; editing or removing one asks for confirmation and leaves a comment in the hosts file.
- DNS names as targets of routes and services, with the IP in sight and links between the tabs.
- The route form suggests a service when the port belongs to a database or queue, and a DNS entry when the target is a network IP.
- Requests tab, with an in-memory log of what went through the proxy and the services.
- Tray icon with the route list and a pause that hands the domains back to the internet.
- PowerShell module that talks to the running app: `New-SeverinoRoute`, `Set-SeverinoDns`, `Disable-SeverinoRoute -Group` and more.
- Backup of routes, services and DNS entries to a JSON file.
- First-run wizard that checks port 80, the helper service and the system proxy.
- New version notice: the app asks GitHub for the latest release at start and once a day, and tells you at the top of the window and in the tray. **Update now** downloads the installer, checks the SHA-256 GitHub published, installs silently and opens the app again, keeping routes, services and settings. The check can be turned off in Settings › About.
- English and Portuguese: the app, the installer and the proxy's error pages follow the Windows language, and Settings › General lets you pick.
- "Clean up everything" and the uninstaller remove what Severino put into Windows.
- Installer for Windows 10 and 11, 64-bit.
- Website at <https://lucassm02.github.io/severino/>, in English and Portuguese, with an intro video and social media images.

[Unreleased]: https://github.com/lucassm02/severino/compare/v0.9.0-rc.1...HEAD
[0.9.0-rc.1]: https://github.com/lucassm02/severino/compare/v0.8.0...v0.9.0-rc.1
[0.8.0]: https://github.com/lucassm02/severino/compare/v0.7.1...v0.8.0
[0.7.1]: https://github.com/lucassm02/severino/compare/v0.7.0...v0.7.1
[0.7.0]: https://github.com/lucassm02/severino/compare/v0.6.0...v0.7.0
[0.6.0]: https://github.com/lucassm02/severino/compare/v0.5.1...v0.6.0
[0.5.1]: https://github.com/lucassm02/severino/compare/v0.5.0...v0.5.1
[0.5.0]: https://github.com/lucassm02/severino/releases/tag/v0.5.0
