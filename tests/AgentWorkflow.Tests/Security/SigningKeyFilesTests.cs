using System.Security.AccessControl;
using System.Security.Principal;
using AgentWorkflow.Application.Security;
using Shouldly;

namespace AgentWorkflow.Tests.Security;

public sealed class SigningKeyFilesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aw-keys-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Private => Path.Combine(_dir, "k", "p.private.pem");

    private string Public => Path.Combine(_dir, "k", "p.public.pem");

    [Fact]
    public void A_new_pair_is_generated_and_loads_as_es256_keys()
    {
        var result = SigningKeyFiles.Ensure(Private, Public);

        result.Created.ShouldBeTrue();
        result.SharedWarning.ShouldBeNull();
        PemKeys.Problem("PrivateKeyPath", Private, PemKeys.PrivateLabels).ShouldBeNull();
        PemKeys.Problem("PublicKeyPath", Public, PemKeys.PublicLabels).ShouldBeNull();
    }

    [Fact]
    public void A_new_private_key_is_owner_only()
    {
        SigningKeyFiles.Ensure(Private, Public);

        SigningKeyFiles.IsOwnerOnly(Private).ShouldBeTrue();
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(Private).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public void An_existing_key_is_kept_and_the_public_half_is_rewritten_from_it()
    {
        SigningKeyFiles.Ensure(Private, Public);
        var privateBefore = File.ReadAllText(Private);
        var publicBefore = File.ReadAllText(Public);
        File.Delete(Public);

        var again = SigningKeyFiles.Ensure(Private, Public);

        again.Created.ShouldBeFalse();
        File.ReadAllText(Private).ShouldBe(privateBefore);
        File.ReadAllText(Public).ShouldBe(publicBefore);
    }

    [Fact]
    public void A_failed_write_leaves_no_partial_private_key()
    {
        Should.Throw<IOException>(() => SigningKeyFiles.Ensure(Private, Public, path => new FailingStream(SigningKeyFiles.OpenOwnerOnly(path))));

        File.Exists(Private).ShouldBeFalse();
    }

    [Fact]
    public void A_rerun_warns_when_others_can_read_the_private_key()
    {
        SigningKeyFiles.Ensure(Private, Public);
        Widen(Private);

        var again = SigningKeyFiles.Ensure(Private, Public);

        again.SharedWarning.ShouldNotBeNull().ShouldContain(Private);
    }

    // A file system that cannot report permissions is unknown: not reported as widened (no false warning), but never passed as owner-only.
    [Fact]
    public void A_file_whose_permissions_cannot_be_read_is_not_reported_as_widened()
    {
        var unknown = Path.Combine(Path.GetDirectoryName(Private)!, "missing.pem");

        SigningKeyFiles.IsKnownShared(unknown).ShouldBeFalse();
    }

    [Fact]
    public void A_file_whose_permissions_cannot_be_read_fails_the_owner_only_gate()
    {
        var unknown = Path.Combine(Path.GetDirectoryName(Private)!, "missing.pem");

        SigningKeyFiles.IsOwnerOnly(unknown).ShouldBeFalse();
    }

    private static void Widen(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = new FileInfo(path);
            var security = info.GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Read, AccessControlType.Allow));
            info.SetAccessControl(security);
        }
        else
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
    }

    private sealed class FailingStream(Stream inner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("disk full");
        public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException("disk full");

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
