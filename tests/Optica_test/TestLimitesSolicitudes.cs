using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Optica.Api.Modules.Autenticacion;
using Optica.Api.Modules.Autenticacion.Controllers;
using Xunit;

namespace Optica.Tests;

// Pruebas de los límites de solicitudes por IP en los endpoints anónimos de cuentas de cliente.
public sealed class TestLimitesSolicitudes
{
    private const string CabeceraIp = "X-Prueba-IP";

    // Levanta un servidor mínimo con las políticas reales; la IP del cliente se simula con una cabecera.
    private static async Task<IHost> CrearServidor(Dictionary<string, string?>? configuracion = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(configuracion ?? []).Build();
        return await new HostBuilder().ConfigureWebHost(web => web.UseTestServer()
            .ConfigureServices(s =>
            {
                s.AddRouting();
                s.AgregarLimitesSolicitudes(config);
            })
            .Configure(app =>
            {
                app.Use(async (contexto, siguiente) =>
                {
                    if (IPAddress.TryParse(contexto.Request.Headers[CabeceraIp], out var ip))
                        contexto.Connection.RemoteIpAddress = ip;
                    await siguiente();
                });
                app.UseRouting();
                app.UseRateLimiter();
                app.UseEndpoints(e =>
                {
                    foreach (var politica in new[]
                    {
                        LimitesSolicitudes.Registro, LimitesSolicitudes.EnvioCorreo,
                        LimitesSolicitudes.Credenciales, LimitesSolicitudes.EliminacionCuenta
                    })
                        e.MapPost($"/{politica}", () => Results.Ok()).RequireRateLimiting(politica);
                });
            })).StartAsync();
    }

    private static Task<HttpResponseMessage> Enviar(IHost servidor, string politica, string ip = "10.0.0.1")
    {
        var solicitud = new HttpRequestMessage(HttpMethod.Post, $"/{politica}");
        solicitud.Headers.Add(CabeceraIp, ip);
        return servidor.GetTestClient().SendAsync(solicitud);
    }

    [Theory]
    [InlineData(LimitesSolicitudes.Registro, 5)]
    [InlineData(LimitesSolicitudes.EnvioCorreo, 5)]
    [InlineData(LimitesSolicitudes.Credenciales, 10)]
    [InlineData(LimitesSolicitudes.EliminacionCuenta, 5)]
    public async Task LimitesPorDefecto_RechazanLaSolicitudSiguienteConMensajeEnEspanol(string politica, int permitidas)
    {
        using var servidor = await CrearServidor();

        for (var i = 0; i < permitidas; i++)
            Assert.Equal(HttpStatusCode.OK, (await Enviar(servidor, politica)).StatusCode);
        using var rechazada = await Enviar(servidor, politica);

        Assert.Equal(HttpStatusCode.TooManyRequests, rechazada.StatusCode);
        var cuerpo = await rechazada.Content.ReadFromJsonAsync<Dictionary<string, string>>();
        Assert.Equal(LimitesSolicitudes.MensajeRechazo, cuerpo!["mensaje"]);
        Assert.True(rechazada.Headers.RetryAfter is not null);
    }

    [Fact]
    public async Task Limite_EsIndependientePorIp()
    {
        using var servidor = await CrearServidor(new() { [$"LimiteSolicitudes:{LimitesSolicitudes.Registro}:Permitidas"] = "1" });

        Assert.Equal(HttpStatusCode.OK, (await Enviar(servidor, LimitesSolicitudes.Registro, "10.0.0.1")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Enviar(servidor, LimitesSolicitudes.Registro, "10.0.0.1")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await Enviar(servidor, LimitesSolicitudes.Registro, "10.0.0.2")).StatusCode);
    }

    [Fact]
    public async Task Limite_EsIndependientePorPolitica()
    {
        using var servidor = await CrearServidor(new() { [$"LimiteSolicitudes:{LimitesSolicitudes.Registro}:Permitidas"] = "1" });

        Assert.Equal(HttpStatusCode.OK, (await Enviar(servidor, LimitesSolicitudes.Registro)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Enviar(servidor, LimitesSolicitudes.Registro)).StatusCode);

        // Agotar el registro no impide iniciar sesión desde la misma IP.
        Assert.Equal(HttpStatusCode.OK, (await Enviar(servidor, LimitesSolicitudes.Credenciales)).StatusCode);
    }

    [Fact]
    public async Task Limite_SePuedeDesactivarPorConfiguracion()
    {
        using var servidor = await CrearServidor(new() { ["LimiteSolicitudes:Habilitado"] = "false" });

        for (var i = 0; i < 20; i++)
            Assert.Equal(HttpStatusCode.OK, (await Enviar(servidor, LimitesSolicitudes.Registro)).StatusCode);
    }

    [Theory]
    [InlineData(typeof(AutenticacionClientesController), nameof(AutenticacionClientesController.Registrar), LimitesSolicitudes.Registro)]
    [InlineData(typeof(AutenticacionClientesController), nameof(AutenticacionClientesController.ReenviarConfirmacion), LimitesSolicitudes.EnvioCorreo)]
    [InlineData(typeof(AutenticacionClientesController), nameof(AutenticacionClientesController.SolicitarRecuperacion), LimitesSolicitudes.EnvioCorreo)]
    [InlineData(typeof(AutenticacionClientesController), nameof(AutenticacionClientesController.IniciarSesion), LimitesSolicitudes.Credenciales)]
    [InlineData(typeof(AutenticacionClientesController), nameof(AutenticacionClientesController.ConfirmarRecuperacion), LimitesSolicitudes.Credenciales)]
    [InlineData(typeof(AutenticacionClientesController), nameof(AutenticacionClientesController.EliminarCuenta), LimitesSolicitudes.EliminacionCuenta)]
    // El formulario de inicio de sesión usa los endpoints comunes; deben tener los mismos límites.
    [InlineData(typeof(InicioSesionController), nameof(InicioSesionController.Iniciar), LimitesSolicitudes.Credenciales)]
    [InlineData(typeof(InicioSesionController), nameof(InicioSesionController.SolicitarRecuperacion), LimitesSolicitudes.EnvioCorreo)]
    [InlineData(typeof(InicioSesionController), nameof(InicioSesionController.ConfirmarRecuperacion), LimitesSolicitudes.Credenciales)]
    [InlineData(typeof(AutenticacionController), nameof(AutenticacionController.IniciarSesionAdministrador), LimitesSolicitudes.Credenciales)]
    [InlineData(typeof(AutenticacionController), nameof(AutenticacionController.SolicitarRecuperacionAdministrador), LimitesSolicitudes.EnvioCorreo)]
    [InlineData(typeof(AutenticacionController), nameof(AutenticacionController.ConfirmarRecuperacionAdministrador), LimitesSolicitudes.Credenciales)]
    public void Controlador_AplicaLaPoliticaEsperadaEnCadaEndpoint(Type controlador, string accion, string politica)
    {
        var metodo = controlador.GetMethod(accion)!;

        var atributo = metodo.GetCustomAttribute<EnableRateLimitingAttribute>();

        Assert.NotNull(atributo);
        Assert.Equal(politica, atributo.PolicyName);
    }
}