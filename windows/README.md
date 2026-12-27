# My Apps SDK for Windows

One file: `MyAppsCloud.cs`. Copy it into the app, from a released version, and write down which one. It needs .NET Framework 4.8 and the references `System.Security` and
`System.Web.Extensions`, and it builds with the C# 5 compiler that comes with Windows.

```csharp
var cloud = new Cloud(new CloudOptions { Package = "com.arafeh.clipvault", Folder = myFolder, Log = Log });
cloud.Changed += changes => { foreach (var c in changes) if (c.Deleted) Remove(c.Id); else Put(c.Id, c.Text, c.ChangedAt); };
cloud.SendEverything += () => cloud.Save(everything.Select(x => new CloudChange { Id = x.Id, Text = x.Json, ChangedAt = x.ChangedAt }));
cloud.SignedOut += () => ShowSignedOut();
cloud.Start();

if (!cloud.HasMyApps) await cloud.OpenMyApps(); // opens the page to get it
await cloud.SignIn();          // My Apps asks the person
cloud.Save("pin-42", json);    // returns at once, also offline
cloud.Delete("pin-42");
```

- Events come on a background thread.
- `Changed`: when it returns, the changes count as received. If it throws, they come again. Don't call `Save` for them.
- `SendEverything`: after signing in, the app sends all it has, each with the time it really changed. The newer one wins.
- An item is text up to 512 KB. Its id is 1 to 100 letters, digits or `_ . : -`. **Ids are not encrypted**: use random ones.
- `SignIn` throws a `CloudException`. Its `Code`: `cancelled` (the person said no), `no-store` (My Apps is not here), `old-store` (it is too old),
  `unknown-app`, `busy`, `offline`. The message can be shown as it is.
- My Apps gives a key only to the copy of the app that it knows from the store, at its installed place. So the app must be in the store.
- `OpenMyApps` opens the person's account in My Apps.
- The server must know the app too: its name goes in `cloud/apps.json` of [myapps](https://github.com/arafeh94/myapps).
- A small app that uses it is in `example/`.
