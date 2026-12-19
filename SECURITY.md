# Security policy

## Supported versions

Only the latest release, and the `main` branch, receive fixes.

## Reporting a vulnerability

Please do not open a public issue for a security problem.

Report it privately through GitHub: on this repository, open the **Security** tab and choose **Report a vulnerability**. You should get a first answer within a week. Once a fix is available, the advisory is published and you are credited unless you prefer otherwise.

Examples of what counts:

- a way to get a package into a library, or into an exported bundle, that bypasses the signature, catalog or hash checks;
- path traversal or file overwrite through a crafted INF, CAB, MS Catalog page or Windows Update response;
- anything that runs code with the administrator rights used by the download or install steps.

WUDriverKit talks to Microsoft's public Windows Update and Update Catalog services. Problems in those services themselves should go to the [Microsoft Security Response Center](https://msrc.microsoft.com/).
