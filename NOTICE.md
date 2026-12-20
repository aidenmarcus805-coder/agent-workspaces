# Third-party components

The project expects locally installed components rather than redistributing their binaries.

- [CUA Driver](https://github.com/trycua/cua) supplies native background GUI automation. Refer to its upstream license and component notices.
- [Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver) is an optional Windows extended-display provider. Refer to its upstream license and signed installer instructions.
- [Microsoft PowerToys](https://github.com/microsoft/PowerToys) optionally restores saved workspace layouts through the extracted Codex++ adapter.
- [Codex++](https://github.com/b-nnett/codex-plusplus) optionally hosts the extracted local adapter. Its code and binary are separate from this project.
- Windows Forms and the Windows native APIs are supplied by the Windows installation.

The MPL 2.0 applies to this repository's project source, subject to any pre-existing third-party rights. Preserve upstream notices when distributing third-party components. Before public release, audit the extracted source for third-party code provenance and machine-specific configuration.
