# MultiCursor (prototipo de diagnóstico)

Dos personas, dos mouse y dos teclados sobre el mismo Windows. Por ahora esto es solo
la herramienta de diagnóstico de los pasos 1 y 2: todavía no hay cursor virtual ni enrutado.

## Compilar y ejecutar (Windows, SDK de .NET 8)

```bash
dotnet run -c Release
```

## Qué probar

1. **Identificación.** Mueve cada mouse, el trackpad, y pulsa teclas en cada teclado.
   Cada dispositivo físico debe aparecer en su propia fila (se pone verde al usarlo).
2. **Bloqueo.** Pulsa "Probar bloqueo". Durante los segundos elegidos el mouse y el teclado
   no responden; sigue moviendo y tecleando. Al terminar, abajo aparece `RESULTADO ... BIEN/MAL`,
   que dice si Raw Input sigue llegando mientras los hooks bloquean.

## Seguridad

- `Ctrl+Alt+Shift+Q` corta el bloqueo (o cierra la app si no hay bloqueo).
- Un hilo vigilante cierra el proceso 3 segundos después del límite, pase lo que pase.
- `Ctrl+Alt+Supr` siempre funciona.

El registro se guarda en `multicursor-registro.txt` junto al .exe. No guarda qué teclas se pulsan.
