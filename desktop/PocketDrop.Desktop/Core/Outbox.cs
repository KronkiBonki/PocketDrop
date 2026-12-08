using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PocketDrop.Core
{
    /// <summary>A file on this PC waiting for one paired phone to fetch it.</summary>
    public sealed class OutboxItem
    {
        public string Id { get; set; } = "";
        /// <summary>The paired device (phone app or browser) it is for.</summary>
        public string DeviceId { get; set; } = "";
        /// <summary>Full path on this PC. The file is not copied: it is read when the phone fetches it.</summary>
        public string Path { get; set; } = "";
        public string Name { get; set; } = "";
        public DateTime AddedUtc { get; set; }
    }

    /// <summary>A waiting file as the phone sees it.</summary>
    public sealed record OutboxEntry(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("modified")] long? Modified);

    /// <summary>
    /// Sending from the PC to a phone. The phone always starts the connection, so the PC keeps the files here until the
    /// phone comes to get them: it lists them ("outbox"), downloads each one ("get") and says when it has saved it ("got").
    /// The list is saved, so it survives a restart. A file that was deleted or moved meanwhile is dropped from the list.
    /// </summary>
    public sealed class Outbox
    {
        private readonly object _gate = new();
        private readonly string _path;
        private List<OutboxItem> _items;

        public Outbox(string? path = null)
        {
            _path = path ?? System.IO.Path.Combine(Settings.ConfigDir, "outbox.json");
            _items = Load(_path);
        }

        /// <summary>Files were added, fetched or removed.</summary>
        public event Action? Changed;

        /// <summary>A phone saved a file (device id, item).</summary>
        public event Action<string, OutboxItem>? Delivered;

        public IReadOnlyList<OutboxItem> Items { get { lock (_gate) return _items.ToList(); } }

        /// <summary>Queues files for a paired device. Folders and missing files are skipped.</summary>
        /// <returns>The files that were added.</returns>
        public IReadOnlyList<OutboxItem> Add(string deviceId, IEnumerable<string> paths)
        {
            var added = new List<OutboxItem>();
            foreach (var p in paths)
            {
                string full;
                try { full = System.IO.Path.GetFullPath(p); }
                catch (Exception) { continue; }
                if (!File.Exists(full)) continue;
                added.Add(new OutboxItem
                {
                    Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant(),
                    DeviceId = deviceId,
                    Path = full,
                    Name = System.IO.Path.GetFileName(full),
                    AddedUtc = DateTime.UtcNow,
                });
            }
            if (added.Count == 0) return added;
            lock (_gate)
            {
                // The same file twice for the same phone: keep only the newest entry.
                _items.RemoveAll(i => i.DeviceId == deviceId && added.Any(a => a.Path == i.Path));
                _items.AddRange(added);
            }
            Save();
            Log.Info($"Outbox: {added.Count} file(s) for {deviceId}");
            Changed?.Invoke();
            return added;
        }

        /// <summary>What is waiting for this device, oldest first. Drops files that no longer exist.</summary>
        public IReadOnlyList<OutboxEntry> For(string deviceId)
        {
            var result = new List<OutboxEntry>();
            var gone = new List<OutboxItem>();
            foreach (var item in Items.Where(i => i.DeviceId == deviceId))
            {
                var info = new FileInfo(item.Path);
                if (!info.Exists)
                {
                    gone.Add(item);
                    continue;
                }
                var modified = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                result.Add(new OutboxEntry(item.Id, item.Name, info.Length, modified > 0 ? modified : null));
            }
            if (gone.Count > 0) RemoveMany(gone.Select(g => g.Id));
            return result;
        }

        public OutboxItem? Find(string deviceId, string? id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            lock (_gate) return _items.FirstOrDefault(i => i.Id == id && i.DeviceId == deviceId);
        }

        /// <summary>The phone saved the file: remove it from the list.</summary>
        public bool MarkDelivered(string deviceId, string? id)
        {
            var item = Find(deviceId, id);
            if (item == null) return false;
            RemoveMany(new[] { item.Id });
            Log.Info($"Outbox: \"{item.Name}\" delivered to {deviceId}");
            Delivered?.Invoke(deviceId, item);
            return true;
        }

        public void Remove(string id) => RemoveMany(new[] { id });

        /// <summary>Everything waiting for a device (for example when it is unpaired).</summary>
        public void RemoveForDevice(string deviceId)
        {
            lock (_gate)
            {
                if (_items.RemoveAll(i => i.DeviceId == deviceId) == 0) return;
            }
            Save();
            Changed?.Invoke();
        }

        private void RemoveMany(IEnumerable<string> ids)
        {
            var set = ids.ToHashSet();
            lock (_gate)
            {
                if (_items.RemoveAll(i => set.Contains(i.Id)) == 0) return;
            }
            Save();
            Changed?.Invoke();
        }

        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        private static List<OutboxItem> Load(string path)
        {
            try
            {
                if (File.Exists(path))
                    return JsonSerializer.Deserialize<List<OutboxItem>>(File.ReadAllText(path)) ?? new List<OutboxItem>();
            }
            catch (Exception ex)
            {
                Log.Error("Could not read the outbox", ex);
            }
            return new List<OutboxItem>();
        }

        private void Save()
        {
            try
            {
                List<OutboxItem> copy;
                lock (_gate) copy = _items.ToList();
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(copy, JsonOptions));
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                File.Move(tmp, _path, overwrite: true);
            }
            catch (Exception ex)
            {
                Log.Error("Could not save the outbox", ex);
            }
        }
    }
}
