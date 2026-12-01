# PC Controller para Windows

PC Controller convierte un teléfono Android en touchpad, teclado y mando multimedia para tu PC. El agente funciona en tu red local y se puede abrir como ejecutable portátil en Windows x64.

La [app de Android](https://github.com/JDGC2002/pc-controller-mobile) descubre el PC mediante DNS-SD o se conecta a la dirección que muestra la ventana. Al vincular por primera vez, compara el código de las dos pantallas y pulsa **Aceptar**. Desde esa ventana también puedes quitar acceso a un celular vinculado.

## Generar el ejecutable

Instala el SDK de .NET 10 y ejecuta este comando desde la raíz. El archivo `dist/PCController.exe` incluye el runtime.

```powershell
dotnet publish PCController.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -o dist
```

El agente escucha en el puerto TCP 45873 y anuncia `_pccontroller._tcp` mediante mDNS. Si Windows pide acceso de red, selecciona tu red privada. El icono de la bandeja permite reabrir o salir de la app. Para probar en un puerto diferente, ejecuta `PCController.exe --port 45876` y usa la dirección manual en Android.

## Usar el mando desde otra red

En **Configurar red privada** está la guía de Tailscale. Vincula primero el celular desde casa. Conecta Windows y Android a la misma red de Tailscale, selecciona su adaptador en Windows y guarda. Copia la dirección privada en la guía de Android y comprueba la conexión apagando el Wi-Fi del celular. [Instalar Tailscale en Windows](https://tailscale.com/docs/install/windows)

Windows consulta la versión disponible al iniciar PC Controller, incluso si arranca en la bandeja, y al volver a abrir su ventana. Si hay una versión nueva, la app muestra un botón para descargarla.

## Funciones de la primera versión

- Touchpad, clics, arrastre, desplazamiento, teclado y teclas multimedia.
- Atajos para navegador, presentaciones y cambio de aplicación. El atajo se dirige a la aplicación activa.
- Portapapeles de texto en ambos sentidos, hasta 1024 unidades UTF-16 por envío.
- Suspensión, reinicio y apagado mediante una opción en la ventana del PC y una segunda confirmación en Android. El agente solicita el cierre normal de las aplicaciones.
- Wake-on-LAN. Conecta primero mediante la dirección IPv4 de la interfaz Ethernet del PC para guardar sus datos en el móvil. En la ficha del equipo, selecciona **Enviar señal de encendido**. La señal requiere hardware y firmware compatibles, alimentación para la tarjeta y acceso a la misma red. [Estados de energía en Windows](https://learn.microsoft.com/en-us/windows/win32/power/system-power-states).

WinForms presenta la interfaz y Kestrel recibe WebSockets sobre TLS. La identidad privada se protege mediante DPAPI de Windows y las credenciales se guardan como hashes. Windows Input ejecuta las acciones del catálogo en la sesión activa del usuario.

## Vista del monitor en Android

Selecciona un celular vinculado y marca **Permitir ver el monitor principal**. El permiso se guarda por celular y empieza desactivado para los vínculos existentes y nuevos. Android puede abrir la vista mientras tenga una sesión de mando autenticada. Durante la captura se indica el estado en la ventana y en el icono de la bandeja. **Detener vista de pantalla** en la bandeja interrumpe esa vista. Desmarcar el permiso o quitar el acceso al celular retira su autorización.

El modo monitor captura la consola física con GDI y envía las imágenes JPEG por un WebSocket TLS separado. En LAN puede capturar hasta 20 imágenes por segundo y 1280 píxeles en el lado largo. Por red privada los límites iniciales son 15 imágenes por segundo y 1024 píxeles. La cadencia efectiva depende de la captura, la red y la decodificación en Android. Cada captura espera a que el teléfono termine de decodificar la anterior. En una conexión lenta se reduce la resolución para evitar acumular imágenes.

El enlace para capturar usa un ticket de un solo uso ligado al canal de control. Los toques directos requieren una vista activa y se limitan al monitor principal. La captura se detiene al bloquear Windows, cambiar de escritorio o retirar el permiso. Los clientes anteriores pueden seguir usando la vista de baja frecuencia.
