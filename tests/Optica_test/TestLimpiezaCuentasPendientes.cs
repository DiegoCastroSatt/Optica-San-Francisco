using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Optica.Api.Data;
using Optica.Api.Modules.AgendaReservas.Models;
using Optica.Api.Modules.AvisosReposicion.Models;
using Optica.Api.Modules.Autenticacion.DTOs;
using Optica.Api.Modules.Autenticacion.Services;
using Optica.Api.Modules.Clientes.Models;
using Optica.Api.Modules.Clientes.Services;
using Optica.Api.Modules.Notificaciones.Interfaces;
using Optica.Api.Modules.Pedidos.Models;
using Optica.Api.Modules.RegistroRecetas.Models;
using Optica.Api.Modules.Resenas.Models;
using Optica.Api.Modules.Ventas.Models;
using Xunit;

namespace Optica.Tests;

// Pruebas de la limpieza de cuentas de cliente que nunca se confirmaron.
public sealed class TestLimpiezaCuentasPendientes : IDisposable
{
    private static readonly DateTimeOffset Ahora = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    private readonly OpticaDbContext db = new(new DbContextOptionsBuilder<OpticaDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
        .Options);

    private readonly RelojFijo reloj = new(Ahora);

    private LimpiezaCuentasPendientesService Servicio() =>
        new(db, reloj, NullLogger<LimpiezaCuentasPendientesService>.Instance);

    // Crea una ficha con su cuenta web; "vencioHace" indica cuánto pasó desde que venció el enlace.
    private async Task<Cliente> CrearClienteAsync(
        string rut, string correo, string estadoCuenta = "PendienteConfirmacion", TimeSpan? vencioHace = null)
    {
        var cliente = new Cliente
        {
            Rut = rut, Nombre = "Ana", Apellido = "Pérez", Telefono = "912345678", Correo = correo, Estado = "Activo"
        };
        db.Clientes.Add(cliente);
        await db.SaveChangesAsync();
        db.CuentasCliente.Add(new CuentaCliente
        {
            IdCliente = cliente.IdCliente,
            Correo = correo,
            CorreoNormalizado = correo.ToUpperInvariant(),
            ContrasenaHash = "hash",
            Estado = estadoCuenta,
            TokenConfirmacionHash = new string('a', 64),
            TokenConfirmacionExpiraUtc = vencioHace is null ? null : Ahora.UtcDateTime - vencioHace.Value
        });
        await db.SaveChangesAsync();
        return cliente;
    }

    [Fact]
    public async Task Limpiar_BorraElAccesoYAnonimizaLaFichaVencidaHaceMasDelPlazo()
    {
        var cliente = await CrearClienteAsync("12345678-5", "ana@example.test", vencioHace: TimeSpan.FromDays(3));

        var limpiadas = await Servicio().LimpiarAsync(CancellationToken.None);

        Assert.Equal(1, limpiadas);
        Assert.Empty(await db.CuentasCliente.ToListAsync());
        // La ficha no se borra: queda anónima e inactiva, igual que al eliminar una cuenta.
        var ficha = await db.Clientes.SingleAsync();
        Assert.Equal(cliente.IdCliente, ficha.IdCliente);
        Assert.Equal($"ANON-{cliente.IdCliente}", ficha.Rut);
        Assert.Equal("Cliente", ficha.Nombre);
        Assert.Equal("Eliminado", ficha.Apellido);
        Assert.Null(ficha.Correo);
        Assert.Null(ficha.Telefono);
        Assert.Equal("Inactivo", ficha.Estado);
    }

    [Fact]
    public async Task Limpiar_RespetaElPlazoTrasElVencimiento()
    {
        await CrearClienteAsync("12345678-5", "ana@example.test", vencioHace: TimeSpan.FromDays(1));

        var limpiadas = await Servicio().LimpiarAsync(CancellationToken.None);

        Assert.Equal(0, limpiadas);
        Assert.Single(await db.CuentasCliente.ToListAsync());
        Assert.Equal("12345678-5", (await db.Clientes.SingleAsync()).Rut);
    }

    [Theory]
    [InlineData("Activa")]
    [InlineData("PendienteActivacion")]
    public async Task Limpiar_NoTocaCuentasActivasNiInvitaciones(string estado)
    {
        await CrearClienteAsync("12345678-5", "ana@example.test", estado, TimeSpan.FromDays(30));

        var limpiadas = await Servicio().LimpiarAsync(CancellationToken.None);

        Assert.Equal(0, limpiadas);
        Assert.Equal(estado, (await db.CuentasCliente.SingleAsync()).Estado);
        Assert.Equal("Ana", (await db.Clientes.SingleAsync()).Nombre);
    }

    [Theory]
    [InlineData("pedido")]
    [InlineData("venta")]
    [InlineData("receta")]
    [InlineData("reserva")]
    [InlineData("resena")]
    [InlineData("aviso")]
    public async Task Limpiar_NoTocaFichasConHistorial(string historial)
    {
        var cliente = await CrearClienteAsync("12345678-5", "ana@example.test", vencioHace: TimeSpan.FromDays(30));
        switch (historial)
        {
            case "pedido": db.Pedidos.Add(new Pedido { Rut = cliente.Rut, Estado = "Entregado", Total = 1000 }); break;
            case "venta": db.Ventas.Add(new Venta { ClienteId = cliente.IdCliente }); break;
            case "receta": db.Recetas.Add(new Receta { ClienteId = cliente.IdCliente, Fecha = DateTime.Today }); break;
            case "reserva": db.Reservas.Add(new Reserva { ClienteId = cliente.IdCliente, HorarioId = 1, Estado = "Atendida" }); break;
            case "resena": db.Resenas.Add(new Resena { IdCliente = cliente.IdCliente, IdProducto = 1, Calificacion = 5 }); break;
            case "aviso": db.AvisosReposicion.Add(new AvisoReposicion { Rut = cliente.Rut, IdProducto = 1 }); break;
        }
        await db.SaveChangesAsync();

        var limpiadas = await Servicio().LimpiarAsync(CancellationToken.None);

        Assert.Equal(0, limpiadas);
        Assert.Single(await db.CuentasCliente.ToListAsync());
        Assert.Equal("12345678-5", (await db.Clientes.SingleAsync()).Rut);
    }

    [Fact]
    public async Task Limpiar_ProcesaVariasCuentasYDejaLasVigentes()
    {
        await CrearClienteAsync("11111111-1", "uno@example.test", vencioHace: TimeSpan.FromDays(5));
        await CrearClienteAsync("22222222-2", "dos@example.test", vencioHace: TimeSpan.FromDays(10));
        await CrearClienteAsync("33333333-3", "tres@example.test", vencioHace: TimeSpan.FromHours(-12));

        var limpiadas = await Servicio().LimpiarAsync(CancellationToken.None);

        Assert.Equal(2, limpiadas);
        var restante = await db.CuentasCliente.Include(c => c.Cliente).SingleAsync();
        Assert.Equal("33333333-3", restante.Cliente!.Rut);
        // Una segunda pasada no vuelve a contar las ya limpiadas.
        Assert.Equal(0, await Servicio().LimpiarAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Limpiar_LiberaElRutYElCorreoParaUnNuevoRegistro()
    {
        var registro = new RegistroClienteRequest
        {
            Nombre = "Ana", Apellido = "Pérez", Rut = "12345678-5", Correo = "ana@example.test",
            Telefono = "912345678", Contrasena = "Optica123!", ConfirmarContrasena = "Optica123!"
        };
        Assert.True((await Autenticacion().RegistrarAsync(registro, CancellationToken.None)).Registrado);
        // Mientras la cuenta pendiente exista, el mismo RUT y correo quedan bloqueados.
        Assert.True((await Autenticacion().RegistrarAsync(registro, CancellationToken.None)).ConflictoExistente);

        var cuenta = await db.CuentasCliente.SingleAsync();
        cuenta.TokenConfirmacionExpiraUtc = Ahora.UtcDateTime - TimeSpan.FromDays(3);
        await db.SaveChangesAsync();
        Assert.Equal(1, await Servicio().LimpiarAsync(CancellationToken.None));

        var nuevo = await Autenticacion().RegistrarAsync(registro, CancellationToken.None);

        Assert.True(nuevo.Registrado);
        Assert.Equal(2, await db.Clientes.CountAsync());
        var cuentaNueva = await db.CuentasCliente.Include(c => c.Cliente).SingleAsync();
        Assert.Equal("PendienteConfirmacion", cuentaNueva.Estado);
        Assert.Equal("ana@example.test", cuentaNueva.Cliente!.Correo);
    }

    private AutenticacionClienteService Autenticacion() => new(
        db,
        new PasswordHasher<CuentaCliente>(),
        new CorreoSimulado(),
        reloj,
        NullLogger<AutenticacionClienteService>.Instance,
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Correo:UrlBaseFrontend"] = "http://localhost:4200"
        }).Build());

    public void Dispose() => db.Dispose();

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }

    private sealed class CorreoSimulado : IEmailService
    {
        public Task<ResultadoEnvioCorreo> EnviarConResultadoAsync(
            string destinatario, string asunto, string cuerpoHtml, CancellationToken cancellationToken, bool importante = false) =>
            Task.FromResult(new ResultadoEnvioCorreo(true));

        public Task<bool> EnviarAsync(
            string? destinatario, string asunto, string cuerpoHtml, CancellationToken cancellationToken,
            bool importante = false, byte[]? adjuntoBytes = null, string? nombreArchivoAdjunto = null,
            string? tipoContenidoAdjunto = null) =>
            Task.FromResult(true);
    }
}
