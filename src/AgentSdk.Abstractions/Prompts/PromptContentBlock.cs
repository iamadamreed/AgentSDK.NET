using System.Text.Json.Serialization;

namespace AgentSdk.Abstractions.Prompts;

/// <summary>
/// Base polymorphic record for multimodal prompt content blocks.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(TextContentBlock), "text")]
[JsonDerivedType(typeof(ImageContentBlock), "image")]
[JsonDerivedType(typeof(AudioContentBlock), "audio")]
[JsonDerivedType(typeof(EmbeddedContextBlock), "context")]
public abstract record PromptContentBlock;
