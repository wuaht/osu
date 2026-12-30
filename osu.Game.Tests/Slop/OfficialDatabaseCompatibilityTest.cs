// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using osu.Framework.Testing;
using osu.Game.Database;

namespace osu.Game.Tests.Slop
{
    [TestFixture]
    [Category("slop")]
    public class OfficialDatabaseCompatibilityTest
    {
        private const string shared_filename = @"client.realm";
        private const string separate_filename = @"client_53.realm";

        private static readonly byte[] shared_content = { 1, 2, 3, 4 };

        private TemporaryNativeStorage storage = null!;

        [SetUp]
        public void SetUp()
        {
            storage = new TemporaryNativeStorage($"{nameof(OfficialDatabaseCompatibilityTest)}-{Guid.NewGuid()}");
            File.WriteAllBytes(storage.GetFullPath(shared_filename, true), shared_content);
        }

        [TearDown]
        public void TearDown() => storage.Dispose();

        [Test]
        public void TestSameVersionUsesSharedDatabase()
        {
            string filename = OfficialDatabaseCompatibility.GetDatabaseFilename(storage, shared_filename, 53, 53, out bool separate);

            Assert.That(filename, Is.EqualTo(shared_filename));
            Assert.That(separate, Is.False);
            Assert.That(storage.Exists(separate_filename), Is.False);
        }

        [Test]
        public void TestUnknownOfficialVersionUsesSharedDatabase()
        {
            string filename = OfficialDatabaseCompatibility.GetDatabaseFilename(storage, shared_filename, 53, null, out bool separate);

            Assert.That(filename, Is.EqualTo(shared_filename));
            Assert.That(separate, Is.False);
            Assert.That(storage.Exists(separate_filename), Is.False);
        }

        [Test]
        public void TestNewerOfficialVersionUsesSharedDatabase()
        {
            // the shared database being too new is handled by RealmAccess when opening it.
            string filename = OfficialDatabaseCompatibility.GetDatabaseFilename(storage, shared_filename, 53, 54, out bool separate);

            Assert.That(filename, Is.EqualTo(shared_filename));
            Assert.That(separate, Is.False);
        }

        [Test]
        public void TestNewerClientVersionUsesCopyOfSharedDatabase()
        {
            var sharedLastWrite = File.GetLastWriteTimeUtc(storage.GetFullPath(shared_filename));

            string filename = OfficialDatabaseCompatibility.GetDatabaseFilename(storage, shared_filename, 53, 52, out bool separate);

            Assert.That(filename, Is.EqualTo(separate_filename));
            Assert.That(separate, Is.True);
            Assert.That(File.ReadAllBytes(storage.GetFullPath(separate_filename)), Is.EqualTo(shared_content));

            // the shared database must stay untouched.
            Assert.That(File.ReadAllBytes(storage.GetFullPath(shared_filename)), Is.EqualTo(shared_content));
            Assert.That(File.GetLastWriteTimeUtc(storage.GetFullPath(shared_filename)), Is.EqualTo(sharedLastWrite));
        }

        [Test]
        public void TestExistingCopyIsReused()
        {
            byte[] copyContent = { 5, 6, 7 };
            File.WriteAllBytes(storage.GetFullPath(separate_filename), copyContent);

            string filename = OfficialDatabaseCompatibility.GetDatabaseFilename(storage, shared_filename, 53, 52, out bool separate);

            Assert.That(filename, Is.EqualTo(separate_filename));
            Assert.That(separate, Is.True);
            Assert.That(File.ReadAllBytes(storage.GetFullPath(separate_filename)), Is.EqualTo(copyContent));
            Assert.That(File.ReadAllBytes(storage.GetFullPath(shared_filename)), Is.EqualTo(shared_content));
        }

        [Test]
        public void TestNewerClientVersionWithoutSharedDatabase()
        {
            storage.Delete(shared_filename);

            string filename = OfficialDatabaseCompatibility.GetDatabaseFilename(storage, shared_filename, 53, 52, out bool separate);

            Assert.That(filename, Is.EqualTo(separate_filename));
            Assert.That(separate, Is.True);

            // realm creates the database on first access, there is nothing to copy from.
            Assert.That(storage.GetFiles(string.Empty).ToArray(), Is.Empty);
        }

        [Test]
        public void TestMoreRecentCopyReplacesSharedDatabase()
        {
            byte[] copyContent = { 5, 6, 7 };
            writeCopy(separate_filename, copyContent, 1);

            string filename = OfficialDatabaseCompatibility.GetDatabaseFilename(storage, shared_filename, 53, 53, out bool separate);

            Assert.That(filename, Is.EqualTo(shared_filename));
            Assert.That(separate, Is.False);
            Assert.That(read(shared_filename), Is.EqualTo(copyContent));
            Assert.That(storage.Exists(separate_filename), Is.False);
            Assert.That(read(getBackups().Single()), Is.EqualTo(shared_content));

            // nothing left to do on next startup.
            OfficialDatabaseCompatibility.GetDatabaseFilename(storage, shared_filename, 53, 53, out _);
            Assert.That(read(shared_filename), Is.EqualTo(copyContent));
            Assert.That(getBackups(), Has.Length.EqualTo(1));
        }

        [TestCase(-1)]
        [TestCase(0)]
        public void TestCopyWhichIsNotMoreRecentIsIgnored(int hoursAfterShared)
        {
            byte[] copyContent = { 5, 6, 7 };
            writeCopy(separate_filename, copyContent, hoursAfterShared);

            string filename = OfficialDatabaseCompatibility.GetDatabaseFilename(storage, shared_filename, 53, 53, out bool separate);

            Assert.That(filename, Is.EqualTo(shared_filename));
            Assert.That(separate, Is.False);
            Assert.That(read(shared_filename), Is.EqualTo(shared_content));
            Assert.That(read(separate_filename), Is.EqualTo(copyContent));
            Assert.That(getBackups(), Is.Empty);
        }

        [Test]
        public void TestMoreRecentCopyIsIgnoredWithUnknownOfficialVersion()
        {
            writeCopy(separate_filename, new byte[] { 5, 6, 7 }, 1);

            string filename = OfficialDatabaseCompatibility.GetDatabaseFilename(storage, shared_filename, 53, null, out _);

            Assert.That(filename, Is.EqualTo(shared_filename));
            Assert.That(read(shared_filename), Is.EqualTo(shared_content));
            Assert.That(storage.Exists(separate_filename), Is.True);
        }

        [Test]
        public void TestMostRecentSupportedCopyIsAdopted()
        {
            writeCopy(@"client_51.realm", new byte[] { 51 }, 1);
            writeCopy(@"client_52.realm", new byte[] { 52 }, 2);
            // too new for this client, and a backup.
            writeCopy(@"client_54.realm", new byte[] { 54 }, 3);
            writeCopy(@"client_1700000000000_newer_version.realm", new byte[] { 99 }, 4);

            OfficialDatabaseCompatibility.GetDatabaseFilename(storage, shared_filename, 53, 53, out bool separate);

            Assert.That(separate, Is.False);
            Assert.That(read(shared_filename), Is.EqualTo(new byte[] { 52 }));
            Assert.That(storage.Exists(@"client_51.realm"), Is.True);
            Assert.That(storage.Exists(@"client_54.realm"), Is.True);
        }

        [Test]
        public void TestCopyIsAdoptedWithoutSharedDatabase()
        {
            storage.Delete(shared_filename);
            File.WriteAllBytes(storage.GetFullPath(separate_filename), new byte[] { 5 });

            string filename = OfficialDatabaseCompatibility.GetDatabaseFilename(storage, shared_filename, 53, 53, out _);

            Assert.That(filename, Is.EqualTo(shared_filename));
            Assert.That(read(shared_filename), Is.EqualTo(new byte[] { 5 }));
            Assert.That(getBackups(), Is.Empty);
        }

        [Test]
        public void TestCopyStaysInUseIfBackupFails()
        {
            byte[] copyContent = { 5, 6, 7 };
            writeCopy(separate_filename, copyContent, 1);

            // held open exclusively, so it can't be read for the backup.
            using (File.Open(storage.GetFullPath(shared_filename), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                string filename = OfficialDatabaseCompatibility.GetDatabaseFilename(storage, shared_filename, 53, 53, out bool separate);

                Assert.That(filename, Is.EqualTo(separate_filename));
                Assert.That(separate, Is.True);
            }

            Assert.That(read(shared_filename), Is.EqualTo(shared_content));
            Assert.That(read(separate_filename), Is.EqualTo(copyContent));
            Assert.That(storage.GetFiles(string.Empty).Count(), Is.EqualTo(2));
        }

        [Test]
        public void TestNewCopyIsBasedOnMoreRecentPreviousCopy()
        {
            writeCopy(@"client_52.realm", new byte[] { 52 }, 1);

            string filename = OfficialDatabaseCompatibility.GetDatabaseFilename(storage, shared_filename, 53, 51, out bool separate);

            Assert.That(filename, Is.EqualTo(separate_filename));
            Assert.That(separate, Is.True);
            Assert.That(read(separate_filename), Is.EqualTo(new byte[] { 52 }));
            Assert.That(read(@"client_52.realm"), Is.EqualTo(new byte[] { 52 }));
            Assert.That(read(shared_filename), Is.EqualTo(shared_content));
        }

        private void writeCopy(string filename, byte[] content, int hoursAfterShared)
        {
            string path = storage.GetFullPath(filename);

            File.WriteAllBytes(path, content);
            File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(storage.GetFullPath(shared_filename)).AddHours(hoursAfterShared));
        }

        private byte[] read(string filename) => File.ReadAllBytes(storage.GetFullPath(filename));

        private string[] getBackups() => storage.GetFiles(string.Empty, @"*_before_adoption.realm").ToArray();
    }
}
