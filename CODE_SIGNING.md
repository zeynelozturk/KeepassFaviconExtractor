# Code Signing Policy

We plan to use free code signing from [SignPath.io](https://signpath.io/) with a [SignPath Foundation](https://signpath.org/) certificate. Signing is pending approval and setup.

## Signed Artifacts
The signing request will contain only `FaviconExtractor.dll`, built from this repository. Bundled third-party libraries are outside the request.

## Build & Approval Process
- The [DLL build workflow](.github/workflows/build-signpath-artifact.yml) builds the signing input on a GitHub-hosted Windows runner.
- After onboarding, the project maintainer will manually approve release signing requests in SignPath.

## Team Roles
- **Committers and reviewers:** Zeynel Öztürk (@zeynelozturk)
- **Approvers:** Zeynel Öztürk (@zeynelozturk)

## Privacy & Network Behavior
When a user requests an icon, the plugin can contact the entry's website and send its host or domain to external favicon and logo services. Android icon lookup sends the package identifier to Google Play and downloads the icon from the listing's image URL. See [Network and privacy behavior](README.md#network-and-privacy-behavior) for details.
