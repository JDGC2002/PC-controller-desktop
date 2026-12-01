# PC Controller para Windows

PC Controller convierte un teléfono Android en touchpad, teclado y mando multimedia. Desde la v0.6.0 se instala por usuario en Windows 11 x64 y queda disponible en el menú Inicio.

La [app de Android](https://github.com/JDGC2002/pc-controller-mobile) descubre el PC mediante DNS-SD o se conecta a la dirección que muestra la ventana. Al vincular por primera vez, compara el código de las dos pantallas y pulsa **Aceptar**. Desde esa ventana también puedes quitar acceso a un celular vinculado.

## Instalar y actualizar

Si tienes el portable abierto, sal de PC Controller desde la bandeja y ejecuta `PCController-Setup.exe` una vez. El instalador usa los vínculos, permisos y preferencias de la cuenta de Windows actual. Si ya tenías habilitado el inicio con Windows, la app instalada cambia ese acceso directo al ejecutable nuevo.

La app instalada consulta las actualizaciones al abrirse y periódicamente. Cuando hay una versión posterior con instalador disponible, descarga el paquete, verifica su tamaño y SHA-256 y reinicia la app después de instalarlo. Si hay un mando conectado o una solicitud de vinculación pendiente, espera para aplicarlo. Las versiones anteriores que abren el navegador sirven para hacer la transición inicial.

## Portapapeles de imágenes

Con la v0.8.0 en Windows y Android, copia una imagen y abre **Portapapeles** en el mando. Toca **Enviar imagen al PC** o **Copiar imagen del PC**, según el origen, y pégala en una app compatible. Windows debe estar desbloqueado. Las imágenes se transfieren como PNG mediante la conexión cifrada con el mando vinculado, hasta 16 MB y 12 megapíxeles.

## Generar el instalador

Con el SDK de .NET 10 e Inno Setup 6, ejecuta desde este repo:

```powershell
./installer/build.ps1 -InstallerCompiler "C:/Program Files (x86)/Inno Setup 6/ISCC.exe"
```

El archivo queda en `../../dist/v<VERSIÓN>/windows/PCController-Setup.exe`. Para pruebas del agente durante el desarrollo también puedes generar un ejecutable autocontenido.

Instala el SDK de .NET 10 y ejecuta este comando desde la raíz. El archivo `dist/PCController.exe` incluye el runtime.

```powershell
dotnet publish PCController.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -o dist
```

El agente escucha en el puerto TCP 45873 y anuncia `_pccontroller._tcp` mediante mDNS. Si Windows pide acceso de red, selecciona tu red privada. El icono de la bandeja permite reabrir o salir de la app. Para probar en un puerto diferente, ejecuta `PCController.exe --port 45876` y usa la dirección manual en Android.

## Identificar tus celulares

Selecciona un vínculo en **Dispositivos vinculados** y usa **Cambiar alias**. La última conexión te ayuda a distinguir entradas antiguas. Una vez que el Android actualizado se ha autenticado, volver a vincular esa misma instalación reemplaza su credencial y conserva el alias y el permiso de pantalla. Los vínculos antiguos con el mismo nombre conservan sus entradas. Conecta tu teléfono, identifica la entrada que acaba de usarse y retira el acceso de las otras que reconozcas como duplicadas.

## Conectar al Wi-Fi del celular

Activa **Punto de acceso Wi-Fi** en Android. Desde el menú Wi-Fi de Windows, selecciona la red del celular e introduce su contraseña. Abre PC Controller en ambos y toca **Compartir datos** en Android.

Si el PC también está conectado por cable, elige **Configurar conexión → Adaptador local → Wi-Fi** y guarda. Si el celular no descubre el equipo, escribe la **Dirección local** de Windows en **Conectar por IP**. Si Windows bloquea la conexión, marca tu propio punto de acceso como **Red privada** en las propiedades de Wi-Fi y permite PC Controller en redes privadas en el firewall. [Configuración de red de Windows](https://support.microsoft.com/en-gb/windows/experience/connectivity-networking/essential-network-settings-and-tasks-in-windows)

Si la conexión de Windows cambia con la app abierta, PC Controller vuelve a consultar las direcciones en segundo plano. Cuando la nueva red esté lista, revisa **Dirección local** o vuelve a buscar el equipo en el celular si hace falta.

## Usar el mando desde otra red

En **Configurar conexión** está la guía de Tailscale. Vincula primero el celular en una red local. Conecta Windows y Android a la misma red de Tailscale, selecciona su adaptador en Windows y guarda. Copia la dirección privada en la guía de Android y comprueba la conexión apagando el Wi-Fi del celular. [Instalar Tailscale en Windows](https://tailscale.com/docs/install/windows)

Windows consulta la versión disponible al iniciar PC Controller, incluso si arranca en la bandeja, y al volver a abrir su ventana.

## Funciones de la primera versión

- Touchpad, clics, arrastre, desplazamiento, teclado y teclas multimedia.
- Atajos de navegador para la ventana activa. **Ventanas abiertas** abre el selector de Windows con `Ctrl+Alt+Tab`. El touchpad permite elegir una ventana del selector.
- Portapapeles de texto en ambos sentidos, hasta 1024 unidades UTF-16 por envío.
- Suspensión, reinicio y apagado mediante una opción en la ventana del PC y una segunda confirmación en Android. El agente solicita el cierre normal de las aplicaciones.
- Wake-on-LAN. Conecta primero mediante la dirección IPv4 de la interfaz Ethernet del PC para guardar sus datos en el móvil. En la ficha del equipo, selecciona **Enviar señal de encendido**. La señal requiere hardware y firmware compatibles, alimentación para la tarjeta y acceso a la misma red. [Estados de energía en Windows](https://learn.microsoft.com/en-us/windows/win32/power/system-power-states).

WinForms presenta la interfaz y Kestrel recibe WebSockets sobre TLS. La identidad privada se protege mediante DPAPI de Windows y las credenciales se guardan como hashes. Windows Input ejecuta las acciones del catálogo en la sesión activa del usuario.

## Vista del monitor en Android

Selecciona un celular vinculado y marca **Permitir ver el monitor principal**. Para que pueda cambiar de pantalla desde el mando, marca también **Permitir también otros monitores**. Los vínculos anteriores requieren ese segundo permiso para acceder a otros monitores. PC Controller indica cuándo hay una vista activa en la ventana y en la bandeja. Puedes detenerla desde la bandeja o retirar el permiso al celular.

El modo monitor captura la consola física con GDI y envía imágenes JPEG por un WebSocket TLS separado. En LAN puede capturar hasta 20 imágenes por segundo y 1600 píxeles en el lado largo. Por red privada los límites iniciales son 15 imágenes por segundo y 1280 píxeles. La captura conserva la proporción del monitor y se ajusta al tamaño disponible en el teléfono y al tiempo que tarda en recibir y decodificar cada imagen. Cada envío espera la confirmación del último cuadro.

El enlace para capturar usa un ticket de un solo uso ligado al canal de control. Los toques se convierten en coordenadas del monitor que se está viendo. La captura se detiene al bloquear Windows, cambiar de escritorio, retirar el permiso o desconectar el monitor en uso. Los clientes anteriores conservan su vista del monitor principal.
