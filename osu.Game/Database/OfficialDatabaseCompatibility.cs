// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using osu.Framework.Logging;
using osu.Framework.Platform;

namespace osu.Game.Database
{
    /// <summary>
    /// Keeps the realm database usable by an official osu!(lazer) installation which shares the same data folder.
    /// </summary>
    /// <remarks>
    /// This client follows upstream master, which may use a newer realm schema version than the latest official release.
    /// Migrating the shared database would make it unusable for the official release, so in that case a separate copy is used instead,
    /// until the official release supports the same schema version. At that point, the separate copy replaces the shared database if it was used more recently.
    /// </remarks>
    public static class OfficialDatabaseCompatibility
    {
        /// <summary>
        /// The key of the <see cref="AssemblyMetadataAttribute"/> containing the realm schema version of the latest official release.
        /// Embedded at build time via the <c>OfficialRealmSchemaVersion</c> MSBuild property.
        /// </summary>
        public const string METADATA_KEY = @"OfficialRealmSchemaVersion";

        private const string realm_extension = @".realm";

        /// <summary>
        /// The realm schema version of the latest official release, or <see langword="null"/> if it was not embedded at build time
        /// (e.g. local development builds), in which case the shared database is used as normal.
        /// </summary>
        public static int? OfficialSchemaVersion { get; } = readOfficialSchemaVersion();

        /// <summary>
        /// Determines the database file to use for the given schema version.
        /// </summary>
        /// <param name="storage">The storage containing the database.</param>
        /// <param name="filename">The filename of the shared database (e.g. <c>client.realm</c>).</param>
        /// <param name="schemaVersion">The schema version of this client.</param>
        /// <param name="officialSchemaVersion">The schema version of the latest official release, or <see langword="null"/> if unknown.</param>
        /// <param name="usesSeparateDatabase">Whether a separate copy of the shared database is used.</param>
        /// <returns>
        /// <paramref name="filename"/> if the official release supports <paramref name="schemaVersion"/>.
        /// Otherwise, the filename of a separate copy (e.g. <c>client_53.realm</c>), which is created from the shared database if it doesn't exist yet.
        /// The shared database is only ever replaced by a more recently used separate copy, after creating a backup of it,
        /// and only once the official release supports <paramref name="schemaVersion"/>.
        /// </returns>
        public static string GetDatabaseFilename(Storage storage, string filename, int schemaVersion, int? officialSchemaVersion, out bool usesSeparateDatabase)
        {
            if (!filename.EndsWith(realm_extension, StringComparison.Ordinal))
                throw new ArgumentException($@"Filename must end with {realm_extension}.", nameof(filename));

            usesSeparateDatabase = officialSchemaVersion < schemaVersion;

            if (!usesSeparateDatabase)
            {
                // without knowing the official version (e.g. local builds), leave everything as it is.
                if (officialSchemaVersion == null || tryAdoptSeparateDatabase(storage, filename, schemaVersion, out string? remainingFilename))
                    return filename;

                usesSeparateDatabase = true;
                return remainingFilename;
            }

            string separateFilename = $"{filename[..^realm_extension.Length]}_{schemaVersion}{realm_extension}";

            if (storage.Exists(separateFilename))
                return separateFilename;

            // a copy made for an earlier schema version may contain more recent data than the shared database.
            string sourceFilename = findMoreRecentSeparateDatabase(storage, filename, schemaVersion) ?? filename;

            if (storage.Exists(sourceFilename))
            {
                Logger.Log($@"Copying {sourceFilename} to {separateFilename}, as the latest official release only supports schema version {officialSchemaVersion} (this client uses {schemaVersion}).",
                    LoggingTarget.Database);

                copy(storage, sourceFilename, separateFilename);
            }

            return separateFilename;
        }

        /// <summary>
        /// Replaces the shared database with the separate copy used until now, if that was used more recently.
        /// </summary>
        /// <param name="storage">The storage containing the databases.</param>
        /// <param name="filename">The filename of the shared database.</param>
        /// <param name="schemaVersion">The schema version of this client.</param>
        /// <param name="remainingFilename">The filename of the separate copy which has to be used for now, if it could not replace the shared database.</param>
        /// <returns>Whether the shared database should be used.</returns>
        private static bool tryAdoptSeparateDatabase(Storage storage, string filename, int schemaVersion, [NotNullWhen(false)] out string? remainingFilename)
        {
            remainingFilename = findMoreRecentSeparateDatabase(storage, filename, schemaVersion);

            if (remainingFilename == null)
                return true;

            try
            {
                if (storage.Exists(filename))
                {
                    string backupFilename = $"{filename[..^realm_extension.Length]}_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}_before_adoption{realm_extension}";

                    Logger.Log($@"Backing up {filename} to {backupFilename}.", LoggingTarget.Database);
                    copy(storage, filename, backupFilename);
                }

                Logger.Log($@"Replacing {filename} with the more recently used {remainingFilename}, as the official release now supports schema version {schemaVersion}.", LoggingTarget.Database);

                // moving (rather than copying) can't leave a half-written database behind, and ensures the same copy is never adopted twice.
                storage.Move(remainingFilename, filename);
                return true;
            }
            catch (Exception e)
            {
                // e.g. the shared database is in use by the official release. Try again on next startup.
                Logger.Error(e, $@"Could not replace {filename}, continuing to use {remainingFilename}.", LoggingTarget.Database);
                return false;
            }
        }

        /// <summary>
        /// Finds the most recently used separate copy which this client is able to open, if it was used more recently than the shared database.
        /// </summary>
        private static string? findMoreRecentSeparateDatabase(Storage storage, string filename, int schemaVersion)
        {
            string prefix = $"{filename[..^realm_extension.Length]}_";

            string? candidate = storage.GetFiles(string.Empty, $"{prefix}*{realm_extension}")
                                       .Where(f => f.StartsWith(prefix, StringComparison.Ordinal) && f.EndsWith(realm_extension, StringComparison.Ordinal))
                                       // backups use the same prefix, but don't consist of only a schema version.
                                       .Where(f => int.TryParse(f[prefix.Length..^realm_extension.Length], NumberStyles.None, CultureInfo.InvariantCulture, out int version) && version <= schemaVersion)
                                       .MaxBy(lastWriteTime);

            if (candidate == null || (storage.Exists(filename) && lastWriteTime(candidate) <= lastWriteTime(filename)))
                return null;

            return candidate;

            DateTime lastWriteTime(string file) => File.GetLastWriteTimeUtc(storage.GetFullPath(file));
        }

        /// <summary>
        /// Copies a database, ensuring that the destination only exists once it was written completely.
        /// </summary>
        private static void copy(Storage storage, string from, string to)
        {
            string temporaryFilename = $"_{to}_{Guid.NewGuid()}";

            try
            {
                using (var source = storage.GetStream(from))
                using (var destination = storage.GetStream(temporaryFilename, FileAccess.Write, FileMode.CreateNew))
                    source.CopyTo(destination);

                storage.Move(temporaryFilename, to);
            }
            catch
            {
                storage.Delete(temporaryFilename);
                throw;
            }
        }

        private static int? readOfficialSchemaVersion()
        {
            string? value = typeof(OfficialDatabaseCompatibility).Assembly
                                                                 .GetCustomAttributes<AssemblyMetadataAttribute>()
                                                                 .FirstOrDefault(a => a.Key == METADATA_KEY)?.Value;

            return int.TryParse(value, out int version) ? version : null;
        }
    }

    /// <summary>
    /// Thrown when the database was migrated to a newer schema version than this client supports, e.g. by a newer official release.
    /// </summary>
    public class DatabaseTooNewException : Exception
    {
        public DatabaseTooNewException(string filename, Exception innerException)
            : base($@"The database {filename} was created by a newer version of osu! and can't be opened by this client. Please update this client first. Your data has not been modified.",
                innerException)
        {
        }
    }
}
