using Aspire.Hosting.ApplicationModel;

namespace AspireLocalAI;

/// <summary>
/// Records the ROCm image tag that <see cref="LocalAIResourceBuilderExtensions.WithGpu{T}"/> wrote to an Ollama resource,
/// so the tag can be restored when the GPU vendor is switched back to NVIDIA.
/// </summary>
/// <param name="OriginalTag">Image tag before the switch, e.g. <c>latest</c> or <c>0.5.7</c>.</param>
/// <param name="AppliedTag">ROCm tag written by the switch, e.g. <c>rocm</c> or <c>0.5.7-rocm</c>.</param>
internal sealed record OllamaRocmTagAnnotation(string OriginalTag, string AppliedTag) : IResourceAnnotation;
