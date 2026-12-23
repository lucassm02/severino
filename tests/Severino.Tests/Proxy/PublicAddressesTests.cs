using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Severino.Proxy;

namespace Severino.Tests.Proxy;

/// <summary>What an app says about its own address, as the client should read it.</summary>
public class PublicAddressesTests
{
    private static HttpRequest Request(string url)
    {
        var uri = new Uri(url);
        var context = new DefaultHttpContext();
        context.Request.Scheme = uri.Scheme;
        context.Request.Host = new HostString(uri.Authority);
        context.Request.Path = uri.AbsolutePath;
        context.Request.QueryString = new QueryString(uri.Query);
        context.Features.Get<IHttpRequestFeature>()!.RawTarget = uri.PathAndQuery;
        return context.Request;
    }

    private static string? Location(string target, string requested, string value, string? host = null, string stripped = "") =>
        new PublicAddresses(new Uri(target), host, stripped).Location(Request(requested), value);

    private static string? Cookie(string value, string requested = "http://meuapp.sev/", string target = "http://localhost:3000", string stripped = "") =>
        new PublicAddresses(new Uri(target), null, stripped).Cookie(Request(requested), value);

    [Theory]
    [InlineData("http://localhost:3000/login?volta=%2Fpedidos#topo", "https://meuapp.sev/login?volta=%2Fpedidos#topo")]
    [InlineData("http://127.0.0.1:3000/login", "https://meuapp.sev/login")]
    [InlineData("http://[::1]:3000/login", "https://meuapp.sev/login")]
    [InlineData("http://0.0.0.0:3000/login", "https://meuapp.sev/login")]
    [InlineData("HTTP://LOCALHOST:3000", "https://meuapp.sev/")]
    [InlineData("http://localhost:3000?a=1", "https://meuapp.sev/?a=1")]
    [InlineData("//localhost:3000/login", "https://meuapp.sev/login")]
    // Told about HTTPS by X-Forwarded-Proto, but not about the name.
    [InlineData("https://localhost:3000/login", "https://meuapp.sev/login")]
    // Told about the name, but not about HTTPS.
    [InlineData("http://meuapp.sev/login", "https://meuapp.sev/login")]
    public void The_apps_own_address_becomes_the_clients(string value, string expected) =>
        Assert.Equal(expected, Location("http://localhost:3000", "https://meuapp.sev/pedidos", value));

    [Theory]
    [InlineData("/login")]
    [InlineData("login")]
    [InlineData("?pagina=2")]
    [InlineData("")]
    [InlineData("https://meuapp.sev/login")]
    [InlineData("http://localhost:4000/login")] // Another app.
    [InlineData("http://localhost/login")]
    [InlineData("http://192.168.0.10:3000/login")]
    [InlineData("https://conta.exemplo.com/entrar?redirect_uri=http://localhost:3000/volta")]
    [InlineData("http://localhost:3000@exemplo.com/")]
    [InlineData("http://ana@localhost:3000/")]
    [InlineData("meuapp://localhost:3000/abrir")]
    [InlineData("mailto:ana@exemplo.com")]
    [InlineData("http://")]
    [InlineData("//")]
    public void Any_other_address_stays_as_it_came(string value) =>
        Assert.Null(Location("http://localhost:3000", "https://meuapp.sev/pedidos", value));

    [Theory]
    // Its root is the route's path.
    [InlineData("/login", "/api/login")]
    [InlineData("/", "/api/")]
    [InlineData("/apis", "/api/apis")]
    [InlineData("http://localhost:3000/login", "http://meuapp.sev/api/login")]
    // An app that knows its prefix already said it.
    [InlineData("/api", null)]
    [InlineData("/api/login", null)]
    [InlineData("http://localhost:3000/api/login", "http://meuapp.sev/api/login")]
    // Naming the domain is deliberate: the front end lives there.
    [InlineData("http://meuapp.sev/", null)]
    public void A_path_taken_out_comes_back(string value, string? expected) =>
        Assert.Equal(expected, Location("http://localhost:3000", "http://meuapp.sev/api/pedidos", value, stripped: "/api"));

    [Theory]
    [InlineData("/base/login", "/login")]
    [InlineData("/base", "/")]
    [InlineData("http://localhost:3000/base/login", "http://meuapp.sev/login")]
    // Outside what the route reaches: nowhere better to send it.
    [InlineData("/outro", null)]
    [InlineData("http://localhost:3000/outro", null)]
    public void A_target_with_a_path_loses_it(string value, string? expected) =>
        Assert.Equal(expected, Location("http://localhost:3000/base/", "http://meuapp.sev/", value));

    [Theory]
    [InlineData("https://api.empresa.com/login", "https://api.sev/login")]
    [InlineData("http://api.empresa.com/login", "https://api.sev/login")]
    [InlineData("https://10.0.0.50/login", "https://api.sev/login")]
    [InlineData("https://conta.empresa.com/login", null)]
    [InlineData("https://api.empresa.com:8443/login", null)]
    public void The_host_the_target_was_given_is_its_own_too(string value, string? expected) =>
        Assert.Equal(expected, Location("https://10.0.0.50", "https://api.sev/pedidos", value, host: "api.empresa.com"));

    [Fact]
    public void An_app_that_insists_on_https_does_not_turn_into_a_loop()
    {
        // As it was: the browser leaves the route, instead of asking the same address for ever.
        Assert.Null(Location("http://10.0.0.50", "https://api.sev/pedidos?a=1", "https://api.empresa.com/pedidos?a=1", host: "api.empresa.com"));
        Assert.Null(Location("http://10.0.0.50", "http://api.sev/pedidos", "https://10.0.0.50/pedidos"));
        Assert.Null(Location("http://localhost:3000", "https://meuapp.sev/pedidos", "http://meuapp.sev/pedidos"));
        // Back to the same page, after setting a cookie, is not that.
        Assert.Equal("http://meuapp.sev/pedidos", Location("http://localhost:3000", "http://meuapp.sev/pedidos", "http://localhost:3000/pedidos"));
    }

    [Fact]
    public void The_port_the_client_called_is_kept() =>
        Assert.Equal("http://meuapp.sev:8080/login", Location("http://localhost:3000", "http://meuapp.sev:8080/", "http://localhost:3000/login"));

    [Theory]
    [InlineData("s=1; Domain=localhost; Path=/; HttpOnly", "s=1; Path=/; HttpOnly")]
    [InlineData("s=1; path=/; domain=.empresa.com; secure", "s=1; path=/; secure")]
    [InlineData("s=1;Domain=app.sev", "s=1")]
    public void A_domain_the_browser_would_refuse_goes_away(string value, string expected) => Assert.Equal(expected, Cookie(value));

    [Theory]
    [InlineData("s=1")]
    [InlineData("s=1; Path=/app; Secure; SameSite=None")]
    [InlineData("s=Domain=localhost; Path=/")]
    [InlineData("s=1; Domain=meuapp.sev")]
    [InlineData("s=1; Domain=.MeuApp.sev")]
    [InlineData("s=1; Domain=")]
    public void Any_other_cookie_stays_as_it_came(string value) => Assert.Null(Cookie(value));

    [Fact]
    public void A_cookie_for_the_parent_domain_is_kept() => Assert.Null(Cookie("s=1; Domain=meuapp.sev", "http://api.meuapp.sev/"));

    [Theory]
    [InlineData("s=1; Path=/app; HttpOnly", "s=1; Path=/api/app; HttpOnly")]
    [InlineData("s=1; Path=/api/app", null)]
    // Often read by the pages outside the route, like XSRF-TOKEN.
    [InlineData("s=1; Path=/", null)]
    public void A_cookies_path_follows_the_routes(string value, string? expected) =>
        Assert.Equal(expected, Cookie(value, "http://meuapp.sev/api/entrar", stripped: "/api"));
}
