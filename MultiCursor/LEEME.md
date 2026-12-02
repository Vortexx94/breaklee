# MultiCursor (v0.8, modo Mixto y reparto de pantallas)

Dos personas, dos mouse y dos teclados sobre el mismo Windows, una pantalla para cada una.

## Compilar y ejecutar (Windows, SDK de .NET 8)

```bash
dotnet run -c Release
```

## Uso

1. **Emparejar.** "Emparejar mouse del usuario 2" y clic con ese mouse; "Emparejar teclado del
   usuario 2" y una tecla en ese teclado. Se guarda. Todo lo demás es del usuario 1.
2. **Pantalla del usuario 2.** Su flecha naranja queda confinada a esa pantalla y el cursor
   normal del usuario 1 a la otra.
3. **Modo.**
   - *Mixto (recomendado)*: mouse del usuario 2 por mensajes, como en Multiplex; su teclado
     cambia el foco a su ventana antes de cada tecla y lo devuelve cuando teclea el usuario 1.
     El usuario 2 debe hacer clic en su ventana antes de escribir.
   - *Multiplex (simultáneo)*: los clics y teclas del usuario 2 se envían como mensajes a la
     ventana bajo su flecha, sin tocar el cursor ni el foco del usuario 1. Los dos trabajan a la
     vez. Limitaciones: no funciona en juegos ni en programas que leen la entrada directamente;
     los menús contextuales y el arrastre de ventanas no funcionan; de la barra de título solo
     cerrar, minimizar y maximizar; los atajos con Ctrl/Shift pueden fallar según el programa.
   - *Switched (por turnos)*: el usuario 2 toma prestado el cursor real para cada clic y el foco
     para cada tecla. Funciona en más programas, pero los usuarios se interrumpen.
4. **Iniciar sesión.**

"Probar bloqueo" es solo diagnóstico.

## Seguridad

- `Ctrl+Alt+Shift+Q` corta la sesión o el bloqueo (o cierra la app en reposo).
  Durante una sesión también la detecta el hook de teclado, así que funciona con el menú
  Inicio abierto (si "Separar teclados" está marcado).
- "Límite (s)": la sesión termina sola al cumplirse, y un hilo vigilante cierra el proceso
  3 segundos después pase lo que pase.
- `Ctrl+Alt+Supr` siempre funciona.

## Archivos

En `%AppData%\MultiCursor`: `config.json` y `multicursor-registro.txt`.
El registro no guarda qué teclas se pulsan.

## Diagnóstico del teclado (v0.8)

Al terminar una sesión con "Separar teclados", el registro añade tres líneas "Diagnóstico de...":
quién llega antes (hook o Raw Input) y con cuánta espera, si el `WM_INPUT` ya está en la cola
cuando se ejecuta el hook, y cuántas veces la recuperación de 60 ms se precipitó (falsos
positivos). Solo son contadores y tiempos.

## Pendiente

- Icono en la bandeja.
- La entrada que llega sin identificador de dispositivo se ignora durante la sesión.
