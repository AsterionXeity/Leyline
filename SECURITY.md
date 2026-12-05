# Security Policy

## Supported versions

Security fixes go into the latest release. Please update to the [latest release](https://github.com/AsterionXeity/Leyline/releases/latest) before reporting, and check that the problem is still there.

## Reporting a vulnerability

Please **don't** report security problems in a public issue.

Report them privately on GitHub instead: open the repository's **Security** tab and choose **Report a vulnerability**, or go straight to <https://github.com/AsterionXeity/Leyline/security/advisories/new>. Only the maintainer sees the report.

Please include:

- What the problem is and what someone could do with it
- The steps to reproduce it, and the Leyline and Windows versions you used
- Any logs or proof of concept that help show it

You'll get a reply as soon as possible. Once a fix is released, the advisory is published, crediting you unless you'd rather not be named.

## What's in scope

Leyline runs a USB/IP server on `127.0.0.1` for its virtual sound card, installs usbip-win2, can run elevated setup steps, and loads VST plugins. Problems in any of these are in scope. Problems in usbip-win2 itself, or in third-party VST plugins, should go to their own projects.
