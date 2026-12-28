# My Apps SDK for Windows

One file: `MyAppsCloud.cs`. Copy it into the app, from a released version, and write down which one. It works in both:

- **.NET Framework 4.8**, with the references `System.Security` and `System.Web.Extensions`. It builds with the C# 5 compiler that comes with Windows.
- **.NET 8 and later**, in a project for Windows (`net8.0-windows...`). A project without WPF or Windows Forms, such as WinUI, also needs the package
  `System.Security.Cryptography.ProtectedData`. Its files are the same, so an app can move from one to the other.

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
- An item is text up to `cloud.ItemLimit` bytes, 4 MB now: see the first page. Its id is 1 to 100 letters, digits or `_ . : -`. **Ids are not encrypted**: use random ones.
- `SignIn` throws a `CloudException`. Its `Code`: `cancelled` (the person said no), `no-store` (My Apps is not here), `old-store` (it is too old),
  `unknown-app`, `busy`, `offline`. The message can be shown as it is.
- My Apps gives a key only to the copy of the app that it knows from the store, at its installed place. So the app must be in the store.
- An app in a Windows package (MSIX) can come from anywhere: the store's entry names its package family, and My Apps 1.4 or later asks Windows whether the
  program is from that package. `Folder` can be the package's `LocalState`.
- The constructor, `Start` and `Save` never look for My Apps or start it. Only `HasMyApps`, `SignIn`, `OpenMyApps` and what asks the AI do.
- `GetAi`, `AllowAi`, `Ask` and `AskParts` ask the AI on this PC: see the first page.
- `OpenMyApps()` opens the person's account in My Apps. `OpenMyApps("com.arafeh.retouch")` opens that app's page, or its web page when My Apps is not on the PC.
  My Apps up to 1.5 opens on the account or the store instead of the app's page.
- The server must know the app too: its name goes in `cloud/apps.json` of [myapps](https://github.com/arafeh94/myapps).
- A small app that uses it is in `example/`.
