// Notes in a console, the same on all your PCs. Build it in this folder:
//   %WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc -r:System.Security.dll -r:System.Web.Extensions.dll Notes.cs ..\MyAppsCloud.cs
using System;
using System.Collections.Generic;
using System.IO;
using MyAppsSdk;

static class Notes
{
    static void Main()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyAppsNotes");
        var notes = new Dictionary<string, string>(); // a real app keeps these on disk, with the time each one changed
        using (var cloud = new Cloud(new CloudOptions { Package = "com.example.notes", Folder = folder, Log = e => Console.WriteLine("! " + e.Message) }))
        {
            cloud.Changed += list => { lock (notes) foreach (var c in list) { if (c.Deleted) notes.Remove(c.Id); else notes[c.Id] = c.Text; Console.WriteLine(c.Deleted ? "- deleted" : "- " + c.Text); } };
            cloud.SendEverything += () => { lock (notes) foreach (var n in notes) cloud.Save(n.Key, n.Value); };
            cloud.SignedOut += () => Console.WriteLine("Signed out.");
            cloud.Start();
            if (!cloud.HasMyApps) { Console.WriteLine("Get My Apps first."); cloud.OpenMyApps().Wait(); return; }
            if (!cloud.IsSignedIn) cloud.SignIn().Wait();
            Console.WriteLine("Hello " + cloud.Name + ". Write a note, or press Enter to stop.");
            for (string line; !string.IsNullOrEmpty(line = Console.ReadLine()); )
            {
                var id = Guid.NewGuid().ToString("N"); lock (notes) notes[id] = line; cloud.Save(id, line);
            }
        }
    }
}
