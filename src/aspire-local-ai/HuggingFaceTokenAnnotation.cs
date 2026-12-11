using Aspire.Hosting.ApplicationModel;

namespace AspireLocalAI;

/// <summary>
/// Records the Hugging Face token parameter set via <see cref="LocalAIResourceBuilderExtensions.WithHuggingFaceToken"/>,
/// so the environment callback reads the latest reference when the container is started.
/// </summary>
/// <param name="Token">Secret parameter whose value is exposed to the container as <c>HF_TOKEN</c> and <c>HUGGING_FACE_HUB_TOKEN</c>.</param>
internal sealed record HuggingFaceTokenAnnotation(ParameterResource Token) : IResourceAnnotation;
