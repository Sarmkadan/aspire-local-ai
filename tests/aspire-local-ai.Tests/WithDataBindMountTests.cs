using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace AspireLocalAI.Tests;

public class WithDataBindMountTests
{
    private const string HostModelsDir = "/srv/models/ollama";
    private const string HostHfDir = "/srv/models/huggingface";

    [Fact]
    public void WithDataBindMount_OllamaDefault_MountsBindAtOllamaDataPath()
    {
        var appBuilder = DistributedApplication.CreateBuilder();
        var ollama = appBuilder.AddOllama("ollama").WithDataBindMount(HostModelsDir);

        var mount = Assert.Single(ollama.Resource.Annotations.OfType<ContainerMountAnnotation>());

        Assert.Equal(ContainerMountType.BindMount, mount.Type);
        Assert.Equal(HostModelsDir, mount.Source);
        Assert.Equal("/root/.ollama", mount.Target);
        Assert.False(mount.IsReadOnly);
    }

    [Fact]
    public void WithDataBindMount_Vllm_MountsBindAtHuggingFaceCachePath()
    {
        var appBuilder = DistributedApplication.CreateBuilder();
        var vllm = appBuilder.AddVllm("vllm", "Qwen/Qwen2.5-7B-Instruct").WithDataBindMount(HostHfDir);

        var mount = Assert.Single(vllm.Resource.Annotations.OfType<ContainerMountAnnotation>());

        Assert.Equal(ContainerMountType.BindMount, mount.Type);
        Assert.Equal(HostHfDir, mount.Source);
        Assert.Equal("/root/.cache/huggingface", mount.Target);
        Assert.False(mount.IsReadOnly);
    }

    [Fact]
    public void WithDataBindMount_IsReadOnlyTrue_SetsReadOnlyFlag()
    {
        var appBuilder = DistributedApplication.CreateBuilder();
        var ollama = appBuilder.AddOllama("ollama").WithDataBindMount(HostModelsDir, isReadOnly: true);

        var mount = Assert.Single(ollama.Resource.Annotations.OfType<ContainerMountAnnotation>());

        Assert.Equal(ContainerMountType.BindMount, mount.Type);
        Assert.True(mount.IsReadOnly);
    }

    [Fact]
    public void WithDataBindMount_Called_ReturnsSameBuilderInstance()
    {
        var appBuilder = DistributedApplication.CreateBuilder();
        var ollama = appBuilder.AddOllama("ollama");

        var result = ollama.WithDataBindMount(HostModelsDir);

        Assert.Same(ollama, result);
    }

    [Fact]
    public void WithDataBindMount_NullBuilder_ThrowsArgumentNullExceptionForBuilder()
    {
        IResourceBuilder<OllamaResource>? builder = null;

        var ex = Assert.Throws<ArgumentNullException>(() => builder!.WithDataBindMount(HostModelsDir));

        Assert.Equal("builder", ex.ParamName);
    }

    [Fact]
    public void WithDataBindMount_NullSource_ThrowsArgumentNullExceptionForSource()
    {
        var appBuilder = DistributedApplication.CreateBuilder();
        var ollama = appBuilder.AddOllama("ollama");

        var ex = Assert.Throws<ArgumentNullException>(() => ollama.WithDataBindMount(null!));

        Assert.Equal("source", ex.ParamName);
        Assert.Empty(ollama.Resource.Annotations.OfType<ContainerMountAnnotation>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void WithDataBindMount_EmptyOrWhitespaceSource_ThrowsArgumentExceptionForSource(string source)
    {
        var appBuilder = DistributedApplication.CreateBuilder();
        var ollama = appBuilder.AddOllama("ollama");

        var ex = Assert.Throws<ArgumentException>(() => ollama.WithDataBindMount(source));

        Assert.Equal("source", ex.ParamName);
        Assert.Empty(ollama.Resource.Annotations.OfType<ContainerMountAnnotation>());
    }

    [Fact]
    public void WithDataBindMount_AfterWithDataVolume_ThrowsInvalidOperationException()
    {
        var appBuilder = DistributedApplication.CreateBuilder();
        var ollama = appBuilder.AddOllama("ollama").WithDataVolume();

        var ex = Assert.Throws<InvalidOperationException>(() => ollama.WithDataBindMount(HostModelsDir));

        Assert.Contains("/root/.ollama", ex.Message);
        Assert.Single(ollama.Resource.Annotations.OfType<ContainerMountAnnotation>());
    }

    [Fact]
    public void WithDataBindMount_CalledTwice_ThrowsInvalidOperationException()
    {
        var appBuilder = DistributedApplication.CreateBuilder();
        var vllm = appBuilder.AddVllm("vllm", "Qwen/Qwen2.5-7B-Instruct").WithDataBindMount(HostHfDir);

        var ex = Assert.Throws<InvalidOperationException>(() => vllm.WithDataBindMount(HostHfDir));

        Assert.Contains("/root/.cache/huggingface", ex.Message);
        Assert.Single(vllm.Resource.Annotations.OfType<ContainerMountAnnotation>());
    }

    [Fact]
    public void WithDataVolume_AfterWithDataBindMount_ThrowsInvalidOperationException()
    {
        var appBuilder = DistributedApplication.CreateBuilder();
        var ollama = appBuilder.AddOllama("ollama").WithDataBindMount(HostModelsDir);

        var ex = Assert.Throws<InvalidOperationException>(() => ollama.WithDataVolume());

        Assert.Contains("/root/.ollama", ex.Message);
        Assert.Single(ollama.Resource.Annotations.OfType<ContainerMountAnnotation>());
    }

    [Fact]
    public void WithDataVolume_CalledTwice_ThrowsInvalidOperationException()
    {
        var appBuilder = DistributedApplication.CreateBuilder();
        var ollama = appBuilder.AddOllama("ollama").WithDataVolume();

        var ex = Assert.Throws<InvalidOperationException>(() => ollama.WithDataVolume("other-volume"));

        Assert.Contains("/root/.ollama", ex.Message);
        Assert.Single(ollama.Resource.Annotations.OfType<ContainerMountAnnotation>());
    }
}
