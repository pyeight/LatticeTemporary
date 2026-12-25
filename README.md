# Lattice

The networking library of Ranching Together (SR2MP), the Slime Rancher 2 multiplayer mod.

> This repository is temporary, and so is this readme.

It handles the mod's connections: packets, reliable and ordered delivery, encryption, and joining directly or through a
relay. It holds only what the mod uses and is not meant as a general purpose library.

## Building

Needs a recent .NET SDK.

```
dotnet build Lattice.sln -c Release
```

The result is `Lattice/bin/Release/netstandard2.1/Lattice.dll`.

## License

Copyright (c) 2026 pyeight. All rights reserved.

This is not open source. Only Ranching Together may use it; nobody else may use, copy, modify or redistribute any part of
it. See [LICENSE](LICENSE) for the full terms.