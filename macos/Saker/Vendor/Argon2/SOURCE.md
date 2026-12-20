# Argon2 reference implementation (vendored)

Saker Sync derives its keys with Argon2id (saker-sync-server: docs/sync/saker-sync-v1.md, section 3.1). CryptoKit has no Argon2, so
the reference C code is built into Saker, unmodified. Approved by the user as a new dependency (2026-12-13).

- Source: https://github.com/P-H-C/phc-winner-argon2
- Commit: `f57e61e19229e23c4445b85494dbf7c07de721cb` (master, 2021-06-25)
- Licence: CC0 1.0 or Apache 2.0, at our option (`LICENSE`, copied as it is)
- Files: `include/argon2.h` and, from `src/`, `argon2.c`, `core.c`, `core.h`, `encoding.c`, `encoding.h`, `ref.c`
  (the portable implementation; `opt.c` needs x86 SSE), `thread.c`, `thread.h`, and `blake2/blake2.h`,
  `blake2/blake2-impl.h`, `blake2/blake2b.c`, `blake2/blamka-round-ref.h`. `argon2.h` sits beside the sources
  instead of in `include/`; nothing else moved.
- Saker calls only `argon2id_hash_raw` (`SyncCrypto.swift`), with parallelism 1, so no threads are started.
- Checked by the spec's test vectors (`SakerTests/SyncCryptoTests.swift`).

SHA-256 of the files as copied (paths as in the upstream repository):

```
25ed629feca91ca9d361441160c6fbc10318bb0fb3757555b418ed47b705b35b  include/argon2.h
b1289ec7134e8502e9113396fdac89402bf2575ee1b35e33fb7410f2fb63bb6d  src/argon2.c
d6ddc9e28c51d2c3b0d542c0c4678c4d9d788da048e4f557166030d0ef62618b  src/core.c
32f6ab8c0c313d9336d2731a001426b68d246bba5b362fabeaf593c333da7d37  src/core.h
7b9a0c019abc6fca7e6e0a9abd2f7b22a885f8831827cfbd4bfd4502dd9f7806  src/encoding.c
a4e0681ef4b0eb229a35760b603b7a32e9019cfe98c31732f747f087e5e39828  src/encoding.h
9ac347fd8dc737af69bbb93d56ac8b4ab5488152f606880c8d7fc4592e207647  src/ref.c
af2ab481fcf5ef00f1b2deb346bda3642797b417fc0ed98bfb7ae80e716f90d1  src/thread.c
650e713fb584de2e6aeb307e64228f95cef733ea667faa0bb111960aaace30ef  src/thread.h
196cd9adf0660474ea04cb686c122f3ca8c758445c5ff0806f438e6412ac8423  src/blake2/blake2.h
ec9884fe834c30eb362f0cef3432a43a5c496b0d6d1d637a5a590a45bec4d79c  src/blake2/blake2-impl.h
7eb2f3faac14c532fb75f645f518686f3ef0db4c7b9849a1ffc73d262b596281  src/blake2/blake2b.c
8d5fc886bbc0b55af10ac6f1e9a5995a4e8d4abace46642fb1832c84d38c3007  src/blake2/blamka-round-ref.h
ac36638bcfcedb75441a5daeeaf4ef75b565911712583c272830e9fa7fddb590  LICENSE
```

To update: copy the same files from a newer commit, update the commit and the sums, and run the tests.
