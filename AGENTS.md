## Language

- Reply in the user's language. Judge it from the user's first message in the conversation, and keep using it even when tool output, code or files are in another language.

## Git

- Commit straight to `main`. Don't create a separate branch.

## Live site

- Ask the user before applying anything to the live site: restarting the process on port 5080 or republishing it. A restart runs `scripts/run-site.sh`, which publishes the whole working tree, uncommitted changes included.
- To check a change, run the test server below instead.

## Test server

Run it from the repository root, in the background:

```sh
Paper__DataDirectory="$PWD/data" Paper__AnalyticsDirectory="$PWD/.build/test-visits" ASPNETCORE_ENVIRONMENT=Development \
  dotnet run --project src/HnPaper.Web --no-launch-profile --urls http://192.168.50.5:5090
```

- It serves the working tree at http://192.168.50.5:5090, the Mac's LAN address, so the user can open it on other devices on the same network. If the address has changed, `ipconfig getifaddr en0` gives the current one.
- `Paper__AnalyticsDirectory` keeps test visits out of `data/visits`, the live site's visitor counts.
- `Development` matters: outside it the language cookie is `Secure`, and browsers drop it over plain http, so switching languages doesn't stick.
- Keep `--no-launch-profile` and `--urls`. The launch profile (`Properties/launchSettings.json`) listens on port 5080, the live site's port.
- Changes to `.cshtml` and `.cs` files need a restart; files under `wwwroot` (CSS) show up on reload. Stop it with `pkill -f "urls http://192.168.50.5:5090"`.

## Comments

- A comment says only what can't be learned from reading the code: why it is done that way, measurements and test results, what has to stay in sync with another file or an external tool, and traps that are easy to fall into.
- Don't write comments that repeat what the code does, or doc comments that the name alone already explains (`<summary>`, `<param>`).
