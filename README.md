# VoltTray

Aplicación nativa y ligera para Windows 10/11 en **C# (.NET 10)** que muestra el nivel de batería de tus dispositivos inalámbricos en la bandeja del sistema con un panel emergente estilo Windows 11.

## Características

- **Cascos inalámbricos Corsair (USB HID Bragi):** soporte directo para Corsair Virtuoso SE / RGB / XT, HS80 y Void v2 (por receptor USB o cable), leyendo batería y estado de carga sin necesidad de abrir iCUE.
- **Ratones inalámbricos Razer (USB HID):** soporte directo para Razer Viper Ultimate / V2 Pro / V3 Pro, Basilisk, DeathAdder, Naga, Orochi y Cobra (por receptor USB o cable), leyendo batería y estado de carga sin necesidad de Razer Synapse.
- **Mando Xbox:** lectura en tiempo real por Bluetooth LE (GATT Battery Service `0x180F` / `0x2A19`), con respaldo XInput para cable USB y receptor inalámbrico Xbox.
- **Altavoces Bluetooth, AirPods y otros Bluetooth:** lectura nativa mediante Windows PnP (`DEVPKEY_Bluetooth_Battery`) para cualquier dispositivo Bluetooth Classic (HFP) o BLE que reporte batería a Windows, además de mostrar dispositivos de audio Bluetooth conectados aunque no expongan sensor de batería.
- **Icono dinámico sin bordes en la bandeja:** muestra por defecto el dispositivo activo con **menor batería** con estilo limpio tipo RivaTuner OSD (silueta + porcentaje coloreado + barra inferior). Incluye 4 estilos seleccionables desde el menú contextual:
  - *RivaTuner OSD (números + icono)*
  - *Silueta + % encima*
  - *Barras duales*
  - *Anillo doble*
- **Actualización automática e instantánea:** sondeo automático en segundo plano cada 20 segundos y actualización inmediata al conectar o desconectar dispositivos (`WM_DEVICECHANGE`).
- **Alertas de batería baja:** notificación de Windows y aviso sonoro opcional cuando cualquier dispositivo baja del 15 % (una sola vez por ciclo de descarga).
- **Panel estilo Windows 11:** se adapta automáticamente al tema claro/oscuro de Windows e incluye interruptor para **Iniciar con Windows**.

## Descarga y uso

1. Descarga `VoltTray.exe` desde la sección **Releases** (requiere [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)).
2. Ejecuta `VoltTray.exe`.
3. Si Windows 11 oculta el icono bajo la flecha `^`, arrástralo hacia la barra de tareas.

## Compilar desde código fuente

```powershell
dotnet publish VoltTray.csproj -c Release -r win-x64 -o dist
```
