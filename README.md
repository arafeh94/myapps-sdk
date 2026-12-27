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
permission (only files do), but it has to be signed with the store's key.

An app works for everybody without My Apps and without an account: the SDK does nothing with My Apps until the app asks it to sign in or to
open it.

## How big an item can be

The server says it: 4 MB now, 512 KB on an older one, or when the My Apps on the phone is older than 1.4. Ask the SDK every time (`ItemLimit` on Windows,
`itemLimit` on Android) and never write the number down. It counts bytes of UTF-8. `Save` refuses anything bigger with an `ArgumentException`
(Android: `IllegalArgumentException`), also inside `SendEverything`, so leave those items out there: an exception stops the sync until it no longer comes.
Before an app ever reached the server it is 512 KB; it is known by the time `SendEverything` is called. The old constants `MaxItemBytes` and `MAX_ITEM` are what
fits everywhere, 512 KB. All of an app's items together can be 100 MB for a person; past that the status is `Full`, and deleting something makes room.

Android gives at most 2 MB of a database row at once, so an app that keeps big items in SQLite must read them in pieces, or keep them in files.

## Asking the AI

The AI on the person's own PC answers, through My Apps and Relay. It only answers: it runs nothing and opens no files. The app's entry in the store needs
`"ai": ["ask"]`, and the person allows each app once. On Android the app must be signed in; what it asks is locked on the phone so that only the PC can read it.
On Windows no account is needed. Neither the SDK nor My Apps logs or keeps questions and answers.

```kotlin
val now = cloud.ai                                 // instant, for showing the button; CloudListener.aiChanged tells what is new
if (now.state == AiState.NeedsAllow) cloud.allowAi()  // from an "Allow" button: My Apps asks the person
val asked = cloud.ask(message, "Write a short, friendly reply.", failed = { say(it.message) }) { reply -> show(reply) }
asked.cancel()                                     // stops the PC too, and nothing is shown any more
cloud.askParts(message, "Reply in two ways: formal is polite, casual is for friends.", listOf("formal", "casual")) { show(it["formal"], it["casual"]) }
```

```csharp
var now = await cloud.GetAi();                     // cheap, for showing the button; never starts My Apps
if (now.State == AiState.NeedsAllow) now = await cloud.AllowAi();   // from an "Allow" button
try { var reply = await cloud.Ask(message, "Write a short, friendly reply.", stop.Token); if (!stop.IsCancellationRequested) Show(reply); }
catch (CloudException e) { Say(e.Message); } catch (OperationCanceledException) { }
var two = await cloud.AskParts(message, "Reply in two ways: formal is polite, casual is for friends.", new[] { "formal", "casual" }, stop.Token);
```

- Put what the app wants in the instructions and never in the text: the text may be somebody else's words, and they could try to give the AI orders. Treat the answer as text too.
- The states: `Ready`; `NeedsAllow` (offer Allow); `Off` ("Your PC is off", or no connection when `offline` on Android); `NoAi` ("Set up AI on your PC");
  `Limit` (enough for today); `NotDeclared` (hide the feature); `OldStore` (offer `openMyApps`); on Android also `SignedOut` and `Checking`, for a moment at the start.
- The errors have the same words as codes (`off`, `no-ai`, `needs-allow`, `limit` ...), and `expired`, `failed`, `question-too-big`, `answer-too-big`, `too-many`, `offline`. The message can be shown.
- Android: everything returns at once and calls back on the main thread, and after `cancel` there nothing is called. While `live`, a new state comes by itself; otherwise reading `ai`
  looks again when it is older than half a minute.
- Android: an app can have 2 questions open at once, and all apps together 4. One more is `too-many`: wait for an answer first.
- Windows: cancelling ends the task as cancelled, but a task can have ended just before the `await` goes on. So look at the token once more, as above.
- Windows says `Off` also when My Apps isn't running. `Ask` and `AllowAi` start it, so leave the button there.
- In parts, all of them come or it is `failed`. 1 to 8 names, each like `[a-z][a-z0-9_]{0,31}`.

## Files for the other devices

A private place for bigger files, such as videos, for 7 days at most. Only the same person in the same app reaches them. The app makes an id, sends the file, and
puts the id into an item that it syncs; another device reads it there and gets the file. How much an app may keep is decided by the server, and is nothing at first.

```kotlin
val id = cloud.files.newId()                       // needs android.permission.INTERNET in the manifest: the bytes don't go through My Apps
val going = cloud.files.upload(id, CloudSource.of(file), "video/mp4", failed = { say(it.code) }) { sent -> cloud.save(item, textWith(id, sent.until)) }
going.cancel()                                     // the same call again goes on where it was
cloud.files.download(id, File(folder, "video.mp4"), progress = { got, all -> show(got, all) }) { file -> play(file) }
```

```csharp
var id = Cloud.NewFileId(); var sent = await cloud.Upload(id, path, "video/mp4", 7, (n, all) => Show(n, all), stop.Token);
await cloud.Download(id, target, (n, all) => Show(n, all), stop.Token);
```

After a break it goes on by itself. All calls, codes and limits: [`docs/files.md`](https://github.com/arafeh94/myapps/blob/main/docs/files.md) in the My Apps project.

## Versions

Each platform has its own tags, such as `windows-v1.0`. An app stays on the version it copied until someone updates it.

## What the server can see

Everything an app saves is encrypted in the database with a key for each person. The server holds those keys, so whoever runs the
server could read the data. An app that doesn't want that should encrypt its text before saving it.

The full test runs this file against the real server and is in the My Apps project: `cloud/test/sdk-windows` and `cloud/test/sdk-android`.
