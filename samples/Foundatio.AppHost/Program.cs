using Foundatio.AppHost.Extensions;

var builder = DistributedApplication.CreateBuilder(args);

var cache = builder.AddRedis("Redis", port: 6379)
    .WithContainerName("Foundatio-Redis")
    .WithImageTag(ImageTags.Redis)
    .WithEndpointProxySupport(false)
    .WithClearCommand()
    .WithRedisInsight(b => b.WithEndpointProxySupport(false).WithContainerName("Foundatio-RedisInsight")
        .WithUrlForEndpoint("http", u => u.DisplayText = "Cache"));

builder.AddDotnetProject("Foundatio-HostingSample", "../Foundatio.HostingSample/Foundatio.HostingSample.csproj")
    .WithExternalHttpEndpoints()
    .WithReplicas(3)
    .WithReference(cache)
    .WaitFor(cache)
    .WithArgs("all")
    .WithUrls(u =>
    {
        u.Urls.Clear();
        u.Urls.Add(new ResourceUrlAnnotation { Url = "/jobs/status", DisplayText = "Job Status", Endpoint = u.GetEndpoint("http") });
        u.Urls.Add(new ResourceUrlAnnotation { Url = "/jobs/run", DisplayText = "Run Job", Endpoint = u.GetEndpoint("http") });
    });

await builder.Build().RunAsync();
