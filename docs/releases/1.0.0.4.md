# JellyGuard 1.0.0.4

JellyGuard now supports Jellyfin 12.4 on Windows x64 alongside Linux x64 and ARM64. Install JellyGuard from the same catalog on each supported platform and restart Jellyfin after installation. On Windows, allow inbound UDP to the configured Helper UDP Port if clients connect from another machine.

- Applying endpoint settings while the helper is disabled offers to start it.
- Client QR setup closes when you generate and authorize the client. Scan the QR code before closing the result.
- The catalog keeps 1.0.0.3 as a Linux-only rollback option.

The ZIP includes the pinned Go helper for each supported platform, the plugin license and third-party notices. A corresponding source archive is available alongside the installable ZIP.
