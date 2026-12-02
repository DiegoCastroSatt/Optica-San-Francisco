using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Optica.Api.Data;
using Optica.Api.Modules.Clientes.Models;

namespace Optica.Api.Modules.Clientes.Services;

// Limpia los registros web que nunca se confirmaron, con el mismo criterio que la eliminación de cuenta:
// se borra el acceso (correo, contraseña y tokens) y la ficha queda anonimizada (ANON-{id}); no se borra la ficha.
// Así se libera el RUT y el correo para su dueño real y no se guardan contraseñas de registros no verificados.
public sealed class LimpiezaCuentasPendientesService(
    OpticaDbContext db,
    TimeProvider proveedorTiempo,
    ILogger<LimpiezaCuentasPendientesService> logger)
{
    public const string EstadoPendiente = "PendienteConfirmacion";

    // Margen tras el vencimiento del enlace (24 h) para que la persona pueda pedir que se lo reenvíen.
    public static readonly TimeSpan PlazoTrasVencimiento = TimeSpan.FromDays(2);

    private const int TamanoLote = 100;

    public async Task<int> LimpiarAsync(CancellationToken cancellationToken)
    {
        var limite = proveedorTiempo.GetUtcNow().UtcDateTime - PlazoTrasVencimiento;
        var vencida = CuentaVencida(limite);
        var limpiadas = 0;
        var ultimoId = 0;

        while (true)
        {
            // Se omiten las fichas con historial: si el personal ya registró pedidos, ventas, recetas, reservas,
            // reseñas o avisos, se trata de una persona real y su caso lo resuelve el personal.
            var lote = await db.CuentasCliente
                .Where(vencida)
                .Where(c => c.IdCuenta > ultimoId && c.Cliente != null
                    && !db.Pedidos.Any(p => p.Rut == c.Cliente.Rut)
                    && !db.AvisosReposicion.Any(a => a.Rut == c.Cliente.Rut)
                    && !db.Ventas.Any(v => v.ClienteId == c.IdCliente)
                    && !db.Recetas.Any(r => r.ClienteId == c.IdCliente)
                    && !db.Reservas.Any(r => r.ClienteId == c.IdCliente)
                    && !db.Resenas.Any(r => r.IdCliente == c.IdCliente))
                .OrderBy(c => c.IdCuenta)
                .Select(c => new { c.IdCuenta, c.IdCliente })
                .Take(TamanoLote)
                .ToListAsync(cancellationToken);
            if (lote.Count == 0) break;

            foreach (var candidata in lote)
                if (await AnonimizarAsync(candidata.IdCuenta, candidata.IdCliente, vencida, cancellationToken))
                    limpiadas++;
            ultimoId = lote[^1].IdCuenta;
        }

        if (limpiadas > 0)
            logger.LogInformation("Se limpiaron {Cantidad} cuentas de cliente que no se confirmaron.", limpiadas);
        return limpiadas;
    }

    private async Task<bool> AnonimizarAsync(
        int idCuenta, int idCliente, Expression<Func<CuentaCliente, bool>> vencida, CancellationToken cancellationToken)
    {
        await using var transaccion = await db.Database.BeginTransactionAsync(cancellationToken);

        // El borrado repite la condición de vencimiento: si la persona pidió un enlace nuevo entretanto, no se toca.
        bool borrada;
        if (db.Database.IsRelational())
        {
            borrada = await db.CuentasCliente.Where(vencida).Where(c => c.IdCuenta == idCuenta)
                .ExecuteDeleteAsync(cancellationToken) == 1;
        }
        else
        {
            var cuenta = await db.CuentasCliente.Where(vencida)
                .SingleOrDefaultAsync(c => c.IdCuenta == idCuenta, cancellationToken);
            if (cuenta is not null) db.CuentasCliente.Remove(cuenta);
            borrada = cuenta is not null;
        }
        if (!borrada)
        {
            await transaccion.RollbackAsync(cancellationToken);
            return false;
        }

        var cliente = await db.Clientes.SingleAsync(c => c.IdCliente == idCliente, cancellationToken);
        EliminacionCuentaClienteService.AnonimizarFicha(cliente);
        await db.SaveChangesAsync(cancellationToken);
        await transaccion.CommitAsync(cancellationToken);
        return true;
    }

    private static Expression<Func<CuentaCliente, bool>> CuentaVencida(DateTime limite) =>
        c => c.Estado == EstadoPendiente
            && c.TokenConfirmacionExpiraUtc != null
            && c.TokenConfirmacionExpiraUtc < limite;
}
