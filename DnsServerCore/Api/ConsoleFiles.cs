#nullable enable

using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;

namespace DnsServerCore.Api;

/// <summary>
/// Serves the console from the console folder beside the app, at every path outside /api and /sso. Files under
/// /assets/ are served as they are, and a missing one is a 404. Any other GET gets index.html, so the console's own
/// router can read the path. /console/ is the console's former home and redirects to the same page at the root.
/// Every console response carries the console's security headers.
/// </summary>
internal static class ConsoleFiles
{
    public const string FolderName = "console";

    private const string IndexFile = "index.html";
    private const string AssetsFolder = "assets";

    private static readonly PathString AssetsPath = "/" + AssetsFolder;
    private static readonly PathString FormerRoot = "/console";
    private static readonly PathString[] ServerPaths = ["/api", "/sso"];

    /// <param name="frameAncestors">
    /// The CSP frame-ancestors source list, read at each response so a settings change applies at once.
    /// </param>
    public static void Map(IApplicationBuilder app, string appFolder, Func<string> frameAncestors)
    {
        string folder = Path.Combine(appFolder, FolderName);
        IFileProvider files = OpenFolder(folder);
        IFileProvider assets = OpenFolder(Path.Combine(folder, AssetsFolder));

        app.MapWhen(
            static context => !IsServerPath(context.Request.Path),
            branch =>
            {
                branch.Use(
                    (context, next) =>
                    {
                        SetHeaders(context.Response, frameAncestors());

                        if (context.Request.Path.StartsWithSegments(FormerRoot, out PathString rest))
                        {
                            context.Response.Redirect(FromFormerRoot(rest) + context.Request.QueryString);
                            return Task.CompletedTask;
                        }

                        return next(context);
                    }
                );

                branch.UseStaticFiles(new StaticFileOptions { RequestPath = AssetsPath, FileProvider = assets });
                branch.Run(context => ServeIndexAsync(context, files));
            }
        );
    }

    /// <summary>
    /// The policy allows nothing the console doesn't load from its own origin, and no inline script or style.
    /// </summary>
    public static string ContentSecurityPolicy(string frameAncestors) =>
        "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; font-src 'self'; "
        + "connect-src 'self'; manifest-src 'self'; base-uri 'none'; form-action 'self'; "
        + "frame-ancestors " + frameAncestors;

    /// <summary>Paths the server answers itself: the API and the single sign-on callback.</summary>
    public static bool IsServerPath(PathString path)
    {
        foreach (PathString serverPath in ServerPaths)
        {
            if (path.StartsWithSegments(serverPath))
                return true;
        }

        return false;
    }

    /// <summary>
    /// The root path for what followed /console. Leading slashes and backslashes are dropped, since a Location that
    /// starts with two of them names another host.
    /// </summary>
    private static string FromFormerRoot(PathString rest) =>
        new PathString("/" + (rest.Value ?? "").TrimStart('/', '\\')).ToUriComponent();

    private static IFileProvider OpenFolder(string path) =>
        Directory.Exists(path) ? new PhysicalFileProvider(path) : new NullFileProvider();

    private static void SetHeaders(HttpResponse response, string frameAncestors)
    {
        IHeaderDictionary headers = response.Headers;

        // File names carry no version, so the browser checks each file's ETag before reusing it.
        headers.CacheControl = "no-cache";
        headers.ContentSecurityPolicy = ContentSecurityPolicy(frameAncestors);
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "same-origin";
        headers["X-Robots-Tag"] = "noindex, nofollow";

        if (frameAncestors.Equals("'none'", StringComparison.OrdinalIgnoreCase))
            headers.XFrameOptions = "DENY";
    }

    /// <summary>Answers a console route with index.html, and anything else that reached here with a 404.</summary>
    private static Task ServeIndexAsync(HttpContext context, IFileProvider files)
    {
        HttpRequest request = context.Request;
        HttpResponse response = context.Response;
        bool read = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method);
        IFileInfo index = files.GetFileInfo(IndexFile);

        if (!read || request.Path.StartsWithSegments(AssetsPath) || !index.Exists)
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }

        response.ContentType = "text/html; charset=utf-8";
        response.ContentLength = index.Length;

        return HttpMethods.IsHead(request.Method)
            ? Task.CompletedTask
            : response.SendFileAsync(index, context.RequestAborted);
    }
}
