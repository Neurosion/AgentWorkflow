using AgentWorkflow.Application.Security;
using Shouldly;

namespace AgentWorkflow.Tests.Security;

public sealed class TokenOptionsValidatorTests
{
    private static TokenOptions Es256(string? publicKey = null, string? privateKey = null) =>
        new() { PublicKeyPath = publicKey ?? "", PrivateKeyPath = privateKey ?? "" };

    [Fact]
    public void Es256_needs_no_secret() =>
        new TokenOptionsValidator().Validate(null, Es256(TestKeys.Primary.PublicKeyPath)).Succeeded.ShouldBeTrue();

    [Fact]
    public void Es256_needs_a_public_key_path() =>
        new TokenOptionsValidator().Validate(null, Es256()).FailureMessage!.ShouldContain("PublicKeyPath");

    [Fact]
    public void Es256_needs_a_readable_public_key() =>
        new TokenOptionsValidator().Validate(null, Es256(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".pem")))
            .FailureMessage!.ShouldContain("could not be read");

    // The server must never hold the signing key: a private key at PublicKeyPath is refused, not used.
    [Fact]
    public void Es256_refuses_a_private_key_where_the_public_key_belongs() =>
        new TokenOptionsValidator().Validate(null, Es256(TestKeys.Primary.PrivateKeyPath)).FailureMessage!.ShouldContain("PUBLIC KEY");

    [Fact]
    public void The_server_validator_ignores_the_private_key() =>
        new TokenOptionsValidator().Validate(null, Es256(TestKeys.Primary.PublicKeyPath, privateKey: "missing.pem")).Succeeded.ShouldBeTrue();

    [Fact]
    public void The_minter_needs_a_readable_private_key_for_es256() =>
        new MinterOptionsValidator().Validate(null, Es256(TestKeys.Primary.PublicKeyPath)).FailureMessage!.ShouldContain("PrivateKeyPath");

    [Fact]
    public void The_minter_accepts_a_private_key_for_es256() =>
        new MinterOptionsValidator().Validate(null, Es256(TestKeys.Primary.PublicKeyPath, TestKeys.Primary.PrivateKeyPath)).Succeeded.ShouldBeTrue();
}
