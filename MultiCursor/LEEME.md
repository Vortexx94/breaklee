# MultiCursor (v0.2, modo Switched para el mouse)

Dos personas, dos mouse y dos teclados sobre el mismo Windows.

## Compilar y ejecutar (Windows, SDK de .NET 8)

```bash
dotnet run -c Release
```

## Uso

1. **Emparejar.** Pulsa "Emparejar mouse del usuario 2" y haz clic con ese mouse. Se guarda
   para la próxima vez. Todo lo demás (otros mouse, trackpad, teclados) es del usuario 1.
2. **Iniciar sesión.** Aparece una flecha naranja: es el cursor del usuario 2.
   - El usuario 1 usa el cursor normal de Windows.
   - Cuando el usuario 2 hace clic, toma prestado el cursor real un instante, hace el clic
     en su posición y lo devuelve. Si arrastra, lo retiene hasta soltar.
   - Solo uno puede tener un botón pulsado a la vez; el clic del otro se descarta.
   - Lo que se teclea, en cualquier teclado, va a la ventana con foco.
3. **Probar bloqueo.** Diagnóstico: bloquea toda la entrada unos segundos y comprueba que
   Raw Input sigue llegando.

## Seguridad

- `Ctrl+Alt+Shift+Q` corta la sesión o el bloqueo (o cierra la app en reposo).
- "Límite (s)": la sesión termina sola al cumplirse, y un hilo vigilante cierra el proceso
  3 segundos después pase lo que pase.
- `Ctrl+Alt+Supr` siempre funciona.

## Archivos

En `%AppData%\MultiCursor`: `config.json` y `multicursor-registro.txt`.
El registro no guarda qué teclas se pulsan.

## Pendiente

- Teclado propio para el usuario 2 y modo Multiplex (clics realmente simultáneos).
- Icono en la bandeja.
- La entrada que llega sin identificador de dispositivo se ignora durante la sesión.
