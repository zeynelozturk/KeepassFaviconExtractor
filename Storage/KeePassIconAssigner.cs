using System;
using System.IO;
using System.Security;
using System.Security.Cryptography;
using KeePassLib;

namespace FaviconExtractor
{
    internal static class KeePassIconAssigner
    {
        private const uint KdbxSignature1 = 0x9AA2D903;
        private const uint KdbxSignature2 = 0xB54BFB67;
        private const uint Kdbx41 = 0x00040001;

        public static PwUuid AssignNormalizedPngToEntry(PwDatabase database, PwEntry entry, byte[] normalizedPng,
            string iconName = null)
        {
            if (database == null)
            {
                throw new ArgumentNullException(nameof(database));
            }

            if (entry == null)
            {
                throw new ArgumentNullException(nameof(entry));
            }

            if (normalizedPng == null || normalizedPng.Length == 0)
            {
                throw new ArgumentException("Normalized PNG bytes are empty.", nameof(normalizedPng));
            }

            PwUuid targetUuid = FindMatchingCustomIconUuid(database, normalizedPng);
            bool iconCreated = false;

            if (targetUuid == null || targetUuid.IsZero)
            {
                targetUuid = new PwUuid(true);
                var icon = new PwCustomIcon(targetUuid, normalizedPng);
                if (!string.IsNullOrEmpty(iconName) && GetSavedKdbxVersion(database) == Kdbx41)
                {
                    icon.Name = iconName;
                    icon.LastModificationTime = DateTime.UtcNow;
                }

                database.CustomIcons.Add(icon);
                iconCreated = true;
            }

            bool entryChanged = entry.CustomIconUuid == null
                || entry.CustomIconUuid.IsZero
                || !entry.CustomIconUuid.Equals(targetUuid);

            if (entryChanged)
            {
                entry.CustomIconUuid = targetUuid;
                entry.Touch(true);
            }

            if (iconCreated || entryChanged)
            {
                database.Modified = true;
            }

            return targetUuid;
        }

        public static string DescribeIconNaming(PwDatabase database)
        {
            if (database == null || !database.IsOpen)
                return "New icon naming is unavailable because no database is open.";

            uint? version = GetSavedKdbxVersion(database);
            if (!version.HasValue)
                return "New icon naming is disabled because the saved KDBX version could not be verified from a local file.";

            string format = "KDBX " + (version.Value >> 16) + "." + (version.Value & 0xFFFF);
            return version == Kdbx41
                ? "New icon naming is enabled. The database is saved as " + format + "."
                : "New icon naming is disabled. The database is saved as " + format + " and naming requires KDBX 4.1.";
        }

        private static uint? GetSavedKdbxVersion(PwDatabase database)
        {
            byte[] savedHash = database.HashOfFileOnDisk;
            var connection = database.IOConnectionInfo;
            string path = connection?.Path;
            if (savedHash == null || string.IsNullOrEmpty(path) || !connection.IsLocalFile())
                return null;

            try
            {
                // Save As can temporarily change the path. Verify the entire file against
                // KeePass's last successful open/save, holding the same handle throughout.
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var reader = new BinaryReader(stream))
                {
                    if (reader.ReadUInt32() != KdbxSignature1 || reader.ReadUInt32() != KdbxSignature2)
                        return null;

                    uint version = reader.ReadUInt32();
                    stream.Position = 0;
                    using (var sha = SHA256.Create())
                    {
                        if (sha == null || !ByteArraysEqual(savedHash, sha.ComputeHash(stream)))
                            return null;
                    }

                    if (database.IOConnectionInfo != connection || connection.Path != path ||
                        database.HashOfFileOnDisk != savedHash)
                        return null;

                    return version;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException
                || ex is ArgumentException || ex is NotSupportedException || ex is SecurityException
                || ex is CryptographicException || ex is InvalidOperationException)
            {
                return null;
            }
        }

        private static PwUuid FindMatchingCustomIconUuid(PwDatabase database, byte[] normalizedPng)
        {
            foreach (PwCustomIcon customIcon in database.CustomIcons)
            {
                if (customIcon == null || customIcon.ImageDataPng == null)
                {
                    continue;
                }

                if (ByteArraysEqual(customIcon.ImageDataPng, normalizedPng))
                {
                    return customIcon.Uuid;
                }
            }

            return null;
        }

        private static bool ByteArraysEqual(byte[] left, byte[] right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left == null || right == null) return false;
            if (left.Length != right.Length) return false;

            for (int i = 0; i < left.Length; i++)
            {
                if (left[i] != right[i])
                {
                    return false;
                }
            }

            return true;
        }
    }
}
