using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;

namespace Optica.Api.Modules.Autenticacion;

// Límites de solicitudes por IP para los endpoints anónimos de cuentas de cliente.
// Evitan que un script cree cuentas en masa, agote la cuota del SMTP o pruebe contraseñas por fuerza bruta.
public static class LimitesSolicitudes
{
    public const string SeccionConfiguracion = "LimiteSolicitudes";

    public const string Registro = "RegistroCliente";
    public const string EnvioCorreo = "EnvioCorreoCliente";
    public const string Credenciales = "CredencialesCliente";
    public const string EliminacionCuenta = "EliminacionCuentaCliente";

    public const string MensajeRechazo = "Hiciste demasiadas solicitudes en poco tiempo. Espera unos minutos e inténtalo nuevamente.";

    // Valores por defecto; se pueden cambiar en la sección "LimiteSolicitudes" de la configuración.
    private static readonly Dictionary<string, ReglaLimite> ReglasPorDefecto = new()
    {
        [Registro] = new(5, 60),
        [EnvioCorreo] = new(5, 15),
        [Credenciales] = new(10, 1),
        [EliminacionCuenta] = new(5, 60)
    };

    public static IServiceCollection AgregarLimitesSolicitudes(this IServiceCollection services, IConfiguration configuracion)
    {
        var seccion = configuracion.GetSection(SeccionConfiguracion);
        var habilitado = seccion.GetValue("Habilitado", true);

        services.AddRateLimiter(opciones =>
        {
            opciones.OnRejected = async (contexto, cancellationToken) =>
            {
                var respuesta = contexto.HttpContext.Response;
                respuesta.StatusCode = StatusCodes.Status429TooManyRequests;
                if (contexto.Lease.TryGetMetadata(MetadataName.RetryAfter, out var espera))
                    respuesta.Headers.RetryAfter = ((int)Math.Ceiling(espera.TotalSeconds)).ToString();
                await respuesta.WriteAsJsonAsync(new { mensaje = MensajeRechazo }, cancellationToken);
            };

            foreach (var (politica, reglaPorDefecto) in ReglasPorDefecto)
            {
                // Parte de los valores por defecto y aplica lo que venga en la configuración.
                var regla = new ReglaLimite { Permitidas = reglaPorDefecto.Permitidas, VentanaMinutos = reglaPorDefecto.VentanaMinutos };
                seccion.GetSection(politica).Bind(regla);
                opciones.AddPolicy(politica, contexto => habilitado
                    ? RateLimitPartition.GetFixedWindowLimiter(ObtenerIp(contexto), _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = Math.Max(1, regla.Permitidas),
                        Window = TimeSpan.FromMinutes(Math.Max(1, regla.VentanaMinutos)),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    })
                    : RateLimitPartition.GetNoLimiter(ObtenerIp(contexto)));
            }
        });

        // Solo se confía en X-Forwarded-For si se declaran los proxies; si no, cualquiera podría falsear su IP.
        var proxies = seccion.GetSection("ProxiesConfiables").Get<string[]>() ?? [];
        if (proxies.Length > 0)
        {
            services.Configure<ForwardedHeadersOptions>(opciones =>
            {
                opciones.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
                opciones.KnownIPNetworks.Clear();
                opciones.KnownProxies.Clear();
                foreach (var proxy in proxies)
                    if (IPAddress.TryParse(proxy, out var direccion))
                        opciones.KnownProxies.Add(direccion);
            });
        }

        return services;
    }

    public static WebApplication UsarLimitesSolicitudes(this WebApplication app)
    {
        var proxies = app.Configuration.GetSection($"{SeccionConfiguracion}:ProxiesConfiables").Get<string[]>() ?? [];
        if (proxies.Length > 0)
            app.UseForwardedHeaders();
        app.UseRateLimiter();
        return app;
    }

    private static string ObtenerIp(HttpContext contexto) =>
        contexto.Connection.RemoteIpAddress?.ToString() ?? "desconocida";

    public sealed class ReglaLimite
    {
        public ReglaLimite() { }
        public ReglaLimite(int permitidas, int ventanaMinutos) => (Permitidas, VentanaMinutos) = (permitidas, ventanaMinutos);
        public int Permitidas { get; set; }
        public int VentanaMinutos { get; set; }
    }
}
