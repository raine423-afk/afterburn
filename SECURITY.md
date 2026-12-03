# Security policy

## Supported versions

Only the latest release of Afterburn gets security fixes. Please update before reporting a problem.

## Reporting a vulnerability

Please **don't open a public issue** for a security problem.

Report it privately through GitHub instead: open the repository's **Security** tab and choose
**Report a vulnerability**. Include what you found, how to reproduce it, and which Afterburn version you used.

You'll get a reply as soon as possible. Once a fix is released, the report can be made public, with credit to you if
you'd like it.

## What Afterburn does to stay safe

- Builds are made by GitHub Actions from the public source code in this repository. Each release lists a SHA-256
  checksum for its installer, so you can check your download matches.
- The workflows use pinned action versions and read-only permissions; only publishing a release can write to the
  repository.
- Every change and a weekly scheduled run check all NuGet packages (direct and indirect) for known vulnerabilities and
  run CodeQL static analysis.
- Your Nexus Mods API key is stored encrypted for your Windows user account, and crash logs and log bundles have
  keys, tokens and your user name removed before you share them.
