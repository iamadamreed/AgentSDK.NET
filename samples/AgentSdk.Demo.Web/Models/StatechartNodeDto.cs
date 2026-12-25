namespace AgentSdk.Demo.Web;

internal sealed record StatechartNodeDto(
    string Id,
    string Kind,
    string? ParentId,
    string? Description,
    string? AgentSlug);
