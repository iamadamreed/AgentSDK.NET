using AgentSdk.Abstractions.Identifiers;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Harness.Tests;

public sealed class IdentifierTests
{
    [Test]
    [Arguments("a")]
    [Arguments("session_01-AZ")]
    [Arguments("worker-node_42")]
    public async Task Valid_Identifiers_Succeed_Across_All_Value_Objects(string value)
    {
        await Assert.That(new SessionId(value).ToString()).IsEqualTo(value);
        await Assert.That(new RunId(value).ToString()).IsEqualTo(value);
        await Assert.That(new WorkerId(value).ToString()).IsEqualTo(value);
        await Assert.That(new ClientId(value).ToString()).IsEqualTo(value);
        await Assert.That(new AccountId(value).ToString()).IsEqualTo(value);
        await Assert.That(new AgentProviderId(value).ToString()).IsEqualTo(value);
    }

    [Test]
    public async Task MaxLength_Identifier_Succeeds_And_Over_MaxLength_Throws()
    {
        string exact = new('a', IdentifierGuard.MaxLength);
        string tooLong = new('a', IdentifierGuard.MaxLength + 1);

        await Assert.That(new SessionId(exact).Value).IsEqualTo(exact);
        await Assert.That(() => new SessionId(tooLong)).Throws<ArgumentException>();
    }

    [Test]
    [Arguments("")]
    [Arguments("a.b")]
    [Arguments("wild*")]
    [Arguments("wild>")]
    [Arguments("../escape")]
    [Arguments(@"win\path")]
    [Arguments("space inside")]
    public async Task Invalid_Identifiers_Throw_ArgumentException(string value)
    {
        await Assert.That(() => new SessionId(value)).Throws<ArgumentException>();
        await Assert.That(() => new WorkerId(value)).Throws<ArgumentException>();
        await Assert.That(() => new AgentProviderId(value)).Throws<ArgumentException>();
    }

    [Test]
    public async Task BuiltIn_Provider_Identifiers_Match_Canonical_Names()
    {
        await Assert.That(AgentProviderId.Claude.Value).IsEqualTo("claude");
        await Assert.That(AgentProviderId.Antigravity.Value).IsEqualTo("antigravity");
        await Assert.That(AgentProviderId.Grok.Value).IsEqualTo("grok");
    }
}
