using System.Text.Json;
using Microsoft.Data.Sqlite;
using Twig.Core;
using Twig.Infrastructure.Auth;
using Twig.Infrastructure.Config;
using Twig.Infrastructure.GitHub;
using Twig.Infrastructure.Services;
using Twig.Store.Sqlite;

namespace Twig.Server;

internal static class OwnerFieldEditSource
{
    internal static async Task<Result<ReviewedEditSource>> OpenAsync(string home, Guid connection,
        IServiceProvider? hostServices, bool nativeDesktop, CancellationToken ct)
    {
        ServiceProvider? runtime = null;
        CoreWorkspaceHandle? handle = null;
        HttpClient? identity = null;
        try
        {
            var root = Path.Combine(Path.GetDirectoryName(home)!, "work");
            var twig = Path.Combine(root, ".twig");
            var marker = Path.Combine(twig, CoreWorkspaceFactory.FileName);
            if (!File.Exists(marker))
                return Result<ReviewedEditSource>.Fail(ErrorCode.StorageUnavailable, "An initialized owner workspace is required.");
            if (new DirectoryInfo(root).Attributes.HasFlag(FileAttributes.ReparsePoint)
                || new DirectoryInfo(twig).Attributes.HasFlag(FileAttributes.ReparsePoint)
                || new FileInfo(marker).Attributes.HasFlag(FileAttributes.ReparsePoint))
                return Result<ReviewedEditSource>.Fail(ErrorCode.PolicyViolation, "The owner workspace cannot redirect its authority.");
            var paths = TwigPaths.BuildPaths(twig, new TwigConfiguration(), root);
            var config = await TwigConfiguration.LoadSplitAsync(paths, ct);
            if (nativeDesktop && config.ResolveWorkItemProviderKind() != "twig")
                return Result<ReviewedEditSource>.Fail(ErrorCode.PolicyViolation, "The developer owner admits only its native Twig workspace.");
            var services = new ServiceCollection();
            if (hostServices?.GetService<CoreTransportOverride>() is { } transport)
            {
                services.AddSingleton(transport);
                identity = new HttpClient(transport.CreateHandler());
            }
            if (hostServices?.GetService<IGitHubTokenSource>() is { } credentials) services.AddSingleton(credentials);
            services.AddSingleton<IConnectionBindingService>(new ConnectionBindingService(home, patHttpClient: identity));
            services.AddCoreWorkspaceServices(config, paths, executionOwner: true);
            runtime = services.BuildServiceProvider();
            var factory = runtime.GetRequiredService<CoreWorkspaceFactory>();
            using var pinned = File.Open(marker, FileMode.Open, FileAccess.Read, FileShare.Read);
            var document = await JsonSerializer.DeserializeAsync(pinned, CoreWorkspaceJsonContext.Default.CoreWorkspaceDocument, ct);
            if (document is null || document.DatabaseInstance != connection
                || !OwnerFixtureSelection.Same(document.DatabasePath, Path.Combine(twig, "core.db"))
                || new FileInfo(document.DatabasePath).Attributes.HasFlag(FileAttributes.ReparsePoint))
                return Result<ReviewedEditSource>.Fail(ErrorCode.PolicyViolation, "The explicit connection does not identify this owner store.");
            var opened = await factory.OpenAsync(ct, connection);
            if (!opened.IsSuccess) return Result<ReviewedEditSource>.Fail(opened.Error);
            handle = opened.Value;
            var admitted = await factory.AdmitSourceAsync(handle, ct);
            if (!admitted.IsSuccess) return Result<ReviewedEditSource>.Fail(admitted.Error);
            var store = await SqliteStore.OpenAsync(handle.Document.DatabasePath, ct, connection);
            if (!store.IsSuccess) return Result<ReviewedEditSource>.Fail(store.Error);
            var admittedHandle = handle;
            var source = new ReviewedEditSource(handle.Workspace, handle.Source, store.Value,
                token => factory.RevalidateSourceAsync(admittedHandle, token), new SourceLease(handle, runtime, identity));
            (handle, runtime, identity) = (null, null, null);
            return Result<ReviewedEditSource>.Ok(source);
        }
        catch (ConnectionBindingResolutionException)
        {
            return Result<ReviewedEditSource>.Fail(ErrorCode.Unavailable, "The explicit connection could not be admitted.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or SqliteException or TwigConfigurationException)
        {
            return Result<ReviewedEditSource>.Fail(ErrorCode.Unavailable, "The explicit owner source is unavailable.");
        }
        finally
        {
            handle?.Dispose();
            runtime?.Dispose();
            identity?.Dispose();
        }
    }

    private sealed class SourceLease(CoreWorkspaceHandle handle, ServiceProvider runtime, HttpClient? identity) : IDisposable
    {
        public void Dispose()
        {
            handle.Dispose();
            runtime.Dispose();
            identity?.Dispose();
        }
    }
}
