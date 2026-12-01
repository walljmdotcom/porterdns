
## Open

- The device pages have no charts of their own.
- The web UI has no view of a DHCP scope's declined addresses or of the vendor registry's refresh.
- Resolution from the root servers is untested. The root hints come from `named.root` beside the library and are always queried on port 53, so a fake root can't be set up without a production change.
- Four zone paths are untested because each needs port 53, a signed chain from the real root, or hours of real time: a NOTIFY reaching a listening secondary (only the failed attempt is tested), a stub zone refreshing through its own timer and answering with a referral, automatic KSK activation once the parent publishes a DS, and revoking and removing a retired KSK.
- DoT, DoH, and DoQ are tested only where a setup without a private key works, since tests build no certificates with private keys (AGENTS.md).
