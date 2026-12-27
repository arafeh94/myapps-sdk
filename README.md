# My Apps SDK

Lets an app sign in with the person's My Apps account and keep its data the same on all of a person's devices. Changes are sent at once and arrive by
themselves; nothing asks every minute.

| Platform | Where | State |
|---|---|---|
| Windows | [`windows/`](windows/) | One file to copy into the app |
| Android | [`android/`](android/) | One file to copy into the app; its first lines say what the manifest needs |

The server is part of [My Apps](https://github.com/arafeh94/myapps).

## Signing in

Only My Apps itself signs in with Google. An app asks My Apps on the same device, which asks the person once ("Let ClipVault use your
account?") and gives the app a key that reaches only that app's data. On Windows, signing in needs My Apps on the PC and
syncing afterwards does not. On Android everything goes through My Apps on the phone: the app never sees its key and needs no internet
permission, but it has to be signed with the store's key.

An app works for everybody without My Apps and without an account: the SDK does nothing with My Apps until the app asks it to sign in or to
open it.

## How big an item can be

The server says it: 4 MB now, 512 KB on an older one, or when the My Apps on the phone is older than 1.4. Ask the SDK every time (`ItemLimit` on Windows,
`itemLimit` on Android) and never write the number down. It counts bytes of UTF-8. `Save` refuses anything bigger with an `ArgumentException`
(Android: `IllegalArgumentException`), also inside `SendEverything`, so leave those items out there: an exception stops the sync until it no longer comes.
Before an app ever reached the server it is 512 KB; it is known by the time `SendEverything` is called. The old constants `MaxItemBytes` and `MAX_ITEM` are what
fits everywhere, 512 KB. All of an app's items together can be 100 MB for a person; past that the status is `Full`, and deleting something makes room.

Android gives at most 2 MB of a database row at once, so an app that keeps big items in SQLite must read them in pieces, or keep them in files.

## Versions

Each platform has its own tags, such as `windows-v1.0`. An app stays on the version it copied until someone updates it.

## What the server can see

Everything an app saves is encrypted in the database with a key for each person. The server holds those keys, so whoever runs the
server could read the data. An app that doesn't want that should encrypt its text before saving it.

The full test runs this file against the real server and is in the My Apps project: `cloud/test/sdk-windows` and `cloud/test/sdk-android`.
