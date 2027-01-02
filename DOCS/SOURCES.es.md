# Fuentes de la lista de deseos

## Resumen

Steam, gg.deals y AllKeyShop están integrados en la API y en la web. Cualquier otra fuente de la
lista de deseos es un módulo del servidor que implementa el contrato compartido de
`GamesDatabase.Sources`. La API carga los módulos desde una carpeta que decide la administración;
la web pregunta a la API qué módulos y esquemas de enlace debe dibujar, así que los repositorios
públicos no necesitan conocer ninguna fuente externa concreta.

Flujo:

1. `GET /api/steam/wishlist/sources` devuelve los metadatos de los módulos cargados.
2. `GET /api/steam/wishlist/link-schemes` devuelve los esquemas de enlace que la web puede mostrar.
3. Durante un análisis o una consulta individual la API ejecuta los módulos en el servidor y
   guarda sus observaciones en el diccionario `sources` de cada juego, con la clave del módulo.
4. La web pide `/sources` y `/link-schemes` una vez al abrir la lista de deseos y dibuja por cada
   módulo una columna, un filtro, una opción de orden y una ficha en el detalle. Sin módulos la
   lista queda igual; una API antigua sin estos endpoints funciona como si la lista estuviera vacía.

## Configuración

| Ajuste | Ejemplo de entorno | Uso |
| --- | --- | --- |
| `Sources:Directory` | `Sources__Directory=/app/data/sources` | Carpeta con una subcarpeta por módulo. No hay valor por defecto |
| `Sources:TimeoutMilliseconds` | `Sources__TimeoutMilliseconds=8000` | Plazo por consulta, 1-8000 ms |
| `Wishlist:Links:AllowedSchemes` | `Wishlist__Links__AllowedSchemes__0=steam` | Esquemas de enlace adicionales permitidos además de `https` |

Cada carpeta de módulo necesita `module.json` con la propiedad `assembly` indicando el DLL, por
ejemplo `{"assembly":"OtherLibraries.dll"}`. El DLL y su `.deps.json` deben estar a su lado. Los
módulos se cargan en su propio `AssemblyLoadContext` compartiendo el ensamblado
`GamesDatabase.Sources` con la API. Su trabajo se ejecuta dentro del proceso del servidor: instala
solo código de confianza.

## Contrato: `GamesDatabase.Sources` (net10.0, sin dependencias)

```csharp
public interface IWishlistSource
{
    WishlistSourceInfo Info { get; }
    Task<WishlistSourceResult> FindAsync(WishlistSourceQuery query, CancellationToken token);
}
public sealed record WishlistSourceInfo(string Id, string Name, bool SkipsDlc,
    IReadOnlyList<WishlistSourceBadge> Badges);
public sealed record WishlistSourceBadge(string Id, string LabelEs, string LabelEn, string Tone);
public sealed record WishlistSourceQuery(int AppId, string Name, int? ReleaseYear, bool ExactTitle);
public sealed record WishlistSourceResult(string Status) // found | missing | review | unavailable
{
    public string? Url { get; init; }          // solo https
    public string? BadgeId { get; init; }      // declarado en Info.Badges
    public string? Size { get; init; }
    public string? Edition { get; init; }
    public string? CoverUrl { get; init; }     // solo https
    public IReadOnlyList<string>? Tags { get; init; }
    public IReadOnlyList<WishlistSourceLink>? Links { get; init; }
    public bool AlreadyAvailable { get; init; }
    public DateTime? CheckedAt { get; init; }
}
public sealed record WishlistSourceLink(string Id, string LabelEs, string LabelEn, string Href);
```

Validación y recorte:

- `Id` cumple `^[a-z][a-z0-9-]{1,30}$` y no puede ser `steam`, `akp` ni `ggdeals`. Un id repetido
  rechaza el segundo módulo. `Name` no está vacío y tiene como máximo 120 caracteres.
- `Badges`: hasta 20, ids únicos con el mismo patrón, etiquetas no vacías de hasta 120 caracteres
  y `Tone` exactamente `good`, `caution` o `bad`. El `BadgeId` devuelto debe pertenecer al módulo.
- `Links`: hasta 20, ids únicos `^[a-z][a-z0-9-]{0,30}$`, etiquetas recortadas de 1-80
  caracteres y un `Href` aceptado por la política de enlaces.
- `found` se guarda como `status: ok`; `missing` como `unknown` con `reason: noExactMatch`;
  `review` como `unknown` con `reason: needsReview`; `unavailable` como `unavailable` con
  `reason: unreachable`. Los resultados desconocidos o mal formados pasan a `unavailable`.
- Cada consulta tiene un límite de `Sources:TimeoutMilliseconds` (8000 ms por defecto); tras tres
  fallos seguidos el módulo descansa cinco minutos. Un módulo defectuoso no tumba el arranque ni
  el resto del análisis. `SkipsDlc: true` hace que la API responda `skipped`/`dlc` sin llamar al
  módulo.
- Si un módulo no está en `Sources:Directory` no se borran sus observaciones guardadas: se
  conservan en la base, en las copias completas y en las restauraciones, y se ocultan en las
  respuestas normales. Los campos desconocidos de observaciones y decisiones se conservan.

## Política de enlaces

La seguridad de los enlaces es una sola regla en la API (`WishlistLinkPolicy`):

- `https` está siempre permitido (sin credenciales en la URL, host no vacío, hasta 2048
  caracteres).
- Cualquier otro esquema está desactivado por defecto y se activa uno a uno con
  `Wishlist:Links:AllowedSchemes` (por ejemplo `steam` o `vscode`; con variables de entorno
  `Wishlist__Links__AllowedSchemes__0=steam`, `Wishlist__Links__AllowedSchemes__1=vscode`, o una
  cadena separada por comas).
- Prohibidos siempre, aunque se configuren: `http`, `file`, `javascript`, `data`, `vbscript`,
  `blob`, `about`, `content`, `mailto`, `tel`, `ftp`, `ftps`, `ws`, `wss`, `view-source`, `jar`,
  `chrome`, `resource`, `ms-msdt`, `search-ms`, `shell`, `ldap`, `ldaps`, `smb`, `tftp`, `gopher`,
  `irc`.
- Los esquemas no activados no se muestran nunca: los enlaces guardados, los de módulos y los
  resultados de consulta se filtran antes de salir de la API. Un módulo con un esquema
  estructuralmente válido pero desactivado sigue funcionando sin esos enlaces; un enlace prohibido
  o mal formado invalida el resultado del módulo.
- `GET /api/steam/wishlist/link-schemes` devuelve `https` seguido de los esquemas activados. La web
  aplica esa lista directamente sin guardar su propia lista de esquemas y avisa junto a un enlace
  cuando abre otra aplicación.
- Al importar solo se restauran enlaces `https`; los demás solo pueden venir de un módulo del
  servidor.
- Los informes del navegador de la extensión descartan `Links` junto al resto de campos solo de
  módulos; la extensión solo puede reclamar y reportar tareas `akp`.

## Endpoints de la API

- `GET /api/steam/wishlist/sources` (con sesión) → `[{ id, name, skipsDlc, badges }]`.
- `GET /api/steam/wishlist/link-schemes` (con sesión) → `["https", ...activados]`.
- `GET /api/steam/wishlist/observations?country=ES` y los trabajos de análisis devuelven `sources`
  con la clave del módulo y los campos de observación (`status`, `reason`, `sourceUrl`, `badgeId`,
  `size`, `edition`, `coverUrl`, `tags`, `links`, `alreadyAvailable`, `checkedAt`, `previous`, ...).

## Comportamiento de la web

- Una columna por módulo (tamaño enlazado a su página y etiqueta localizada con su `tone`), entrada
  de filtro, orden por estado (`source:<id>`) y tamaño (`size:<id>`), ficha en el detalle con
  revisión manual, entradas en el menú de fila para su página o `Links`, y columnas propias de
  módulo al exportar e importar CSV/JSON.
- Las etiquetas usan `labelEs`/`labelEn` según el idioma de la web. Con 0 módulos no queda columna,
  filtro, orden ni hueco; con 1 la tabla queda como antes; con 2-3 hay scroll horizontal en
  escritorio y rejilla adaptable en móvil. Sin URL no se inventa un buscador para el módulo.
- Un módulo con `status: ok` y `alreadyAvailable` cuenta como alternativa en la recomendación
  («Ya disponible en {nombre}»); `smallBuy` exige al menos un módulo y que todos digan
  `noExactMatch`/`manualMissing`. Sin módulos solo deciden los precios.
- Los enlaces `https` abren en pestaña nueva con `target="_blank" rel="noreferrer"`; los demás
  esquemas activados abren sin `target` y muestran el aviso de aplicación.

## Módulo de ejemplo: `examples/OtherLibraries`

«Otras bibliotecas» lee un JSON local con juegos que ya tienes en otra tienda o suscripción
(`[{ "name", "appId"?, "store", "url"?, "size"? }]`) y devuelve `found` con
`AlreadyAvailable = true`. Sirve de guía y de prueba real. Compílalo con:

```sh
dotnet build examples/OtherLibraries/OtherLibraries.csproj
```

Copia el DLL generado, su `.deps.json`, `module.json` y un `games.json` como
`[{"name":"Ejemplo","appId":123,"store":"Otra tienda","url":"https://example.com/game","size":"12 GB"}]`
en una subcarpeta de módulos y apunta `Sources:Directory` a su carpeta padre.

## Escribir un módulo

1. Referencia `GamesDatabase.Sources`, implementa `IWishlistSource` con un constructor público sin
   parámetros y haz que la consulta sea rápida y respete el token de cancelación.
2. Publica `Info` con ids estables, ambas etiquetas y tonos válidos; declara en `Info.Badges` cada
   `BadgeId` que devuelvas.
3. Devuelve URL `https`, textos y etiquetas acotados y como máximo 20 `Links` únicos; no devuelvas
   HTML.
4. Crea un `module.json` y coloca el DLL, el `.deps.json` y `module.json` en una subcarpeta de
   `Sources:Directory`. Reinicia la API y comprueba en los logs el id del módulo cargado.
5. Prueba carpeta vacía, módulos defectuosos, tiempos agotados, enlaces inválidos y un flujo
   completo (las pruebas del repositorio cubren estos casos).
