import { TestBed } from '@angular/core/testing';
import { NotificacionesAdminService } from './notificaciones-admin.service';

describe('NotificacionesAdminService', () => {
  let service: NotificacionesAdminService;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [NotificacionesAdminService] });
    service = TestBed.inject(NotificacionesAdminService);
  });

  it('mantiene una única notificación conjunta persistente e idempotente', () => {
    service.actualizarSolicitudesReposicion(3);
    const primeraNotificacion = service.notificaciones().find(item => item.solicitudesReposicion);

    expect(primeraNotificacion).toMatchObject({
      titulo: 'Solicitudes de reposición',
      mensaje: 'Usted tiene solicitudes de reposición de 3 clientes.',
      tipo: 'advertencia',
      persistente: true
    });
    expect(primeraNotificacion).toBeDefined();

    service.actualizarSolicitudesReposicion(3);
    expect(service.notificaciones()).toHaveLength(1);
    expect(service.notificaciones()[0]?.id).toBe(primeraNotificacion?.id);

    if (primeraNotificacion) service.eliminar(primeraNotificacion.id);
    expect(service.notificaciones()).toHaveLength(1);
  });

  it('usa el formato de advertencia tanto para stock bajo como para la notificación conjunta', () => {
    service.actualizarAlertasStockBajo([{
      idProducto: 3,
      nombre: 'Armazón bajo',
      stock: 0,
      stockMinimo: 2
    }]);
    service.actualizarSolicitudesReposicion(2);

    expect(service.notificaciones().map(item => item.tipo)).toEqual([
      'advertencia',
      'advertencia'
    ]);
  });

  it('retira la notificación conjunta cuando ya no hay solicitudes sin perder las demás', () => {
    service.agregar({ titulo: 'Otra notificación', mensaje: 'Se conserva.' });
    service.actualizarSolicitudesReposicion(1);

    service.actualizarSolicitudesReposicion(0);

    expect(service.notificaciones()).toHaveLength(1);
    expect(service.notificaciones()[0]?.titulo).toBe('Otra notificación');
  });
});
