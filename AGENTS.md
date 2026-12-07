## Git

- Commit straight to `main`. Don't create a separate branch.

## Live site

- Ask the user before applying anything to the live site: restarting the process on port 5080 or republishing it. A restart runs `scripts/run-site.sh`, which publishes the whole working tree, uncommitted changes included.
- To check a change, run the site on another port (for example 5090) instead.

## Comments

- A comment says only what can't be learned from reading the code: why it is done that way, measurements and test results, what has to stay in sync with another file or an external tool, and traps that are easy to fall into.
- Don't write comments that repeat what the code does, or doc comments that the name alone already explains (`<summary>`, `<param>`).
