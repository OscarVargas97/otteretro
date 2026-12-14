-- #483: qué juegos hay detrás de un id de Steam (ediciones y colecciones), publicado por el catálogo (otteretro-catalogo#231).
CREATE TABLE catalog.steam_app (
    app_id     INTEGER NOT NULL,
    version_id INTEGER NOT NULL,
    run        TEXT,
    PRIMARY KEY (app_id, version_id)
);
-- Una colección tiene una fila por juego: el id de Steam deja de ser único.
DROP INDEX source_store;
CREATE INDEX source_store ON source (store, store_id) WHERE kind = 'store';
