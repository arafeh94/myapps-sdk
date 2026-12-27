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

## Versions

Each platform has its own tags, such as `windows-v1.0`. An app stays on the version it copied until someone updates it.

## What the server can see

Everything an app saves is encrypted in the database with a key for each person. The server holds those keys, so whoever runs the
server could read the data. An app that doesn't want that should encrypt its text before saving it.

The full test runs this file against the real server and is in the My Apps project: `cloud/test/sdk-windows`.
