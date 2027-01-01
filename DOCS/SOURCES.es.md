# Fuentes de la lista de deseos

La administración del servidor puede configurar `Sources:Directory` con un
directorio que contenga una subcarpeta por módulo. Cada subcarpeta necesita
un `module.json` cuya propiedad `assembly` indique el nombre del DLL. No hay
directorio predeterminado.
Por ejemplo: `{"assembly":"OtherLibraries.dll"}`.

Referencia `GamesDatabase.Sources`, implementa `IWishlistSource` y proporciona
un constructor público sin parámetros. `Info` describe la fuente y sus
etiquetas; `FindAsync` recibe el AppID y el título y debe respetar el token de
cancelación. Los resultados son datos, no HTML fiable. Las URL deben usar HTTPS.
`Links` es una lista opcional de hasta 20 enlaces extra `(Id, LabelEs, LabelEn,
Href)` que se muestran como descargas o espejos; las etiquetas tienen como
máximo 80 caracteres.

La seguridad de los enlaces sigue una sola regla en la API. `https` siempre está
permitido. Cualquier otro esquema está desactivado por defecto: la administración
activa esquemas uno a uno con `Wishlist:Links:AllowedSchemes` (por ejemplo `steam`
o `vscode`; con variables de entorno `Wishlist__Links__AllowedSchemes__0=steam`,
`Wishlist__Links__AllowedSchemes__1=vscode`). Los no activados no se muestran
nunca: los enlaces guardados, los de módulos y los resultados de consulta se
filtran antes de salir de la API, y el módulo sigue funcionando sin esos enlaces.
Algunos esquemas (`http`, `file`, `javascript`, `data`, `vbscript`, `blob`,
`mailto`, `ftp`, `ms-msdt`, `search-ms`, `shell` y similares) están prohibidos
aunque se configuren. Al importar solo se aceptan enlaces `https`; los demás solo
pueden venir de un módulo del servidor. Los informes del navegador de la
extensión descartan `Links` junto al resto de campos solo de módulos.
`GET /api/steam/wishlist/link-schemes` devuelve los esquemas permitidos para que
la web aplique la misma regla sin copiarla.

El ejemplo `examples/OtherLibraries` lee `games.json` junto a su DLL.
Compílalo con `dotnet build examples/OtherLibraries/OtherLibraries.csproj` y
copia su DLL y `module.json` a una subcarpeta de módulos. Ejemplo de `games.json`:
`[{"name":"Ejemplo","appId":123,"store":"Otra tienda","url":"https://example.com/game","size":"12 GB"}]`.

Los identificadores usan letras ASCII minúsculas, cifras y guiones; empiezan
por una letra y tienen entre 2 y 31 caracteres. `steam`, `akp` y `ggdeals`
están reservados. Los resultados usan `found`, `missing`, `review` o
`unavailable`; las etiquetas deben declararse en `Info`. El límite es de ocho
segundos y, tras tres fallos consecutivos, se pausa cinco minutos.
`Sources:TimeoutMilliseconds` permite acortar el plazo en pruebas.

Instala solo código de confianza: los módulos se ejecutan dentro del servidor.
