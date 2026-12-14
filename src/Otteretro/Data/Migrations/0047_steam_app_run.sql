-- #487: el .exe ya no viene del catálogo: se busca en la carpeta instalada.
ALTER TABLE catalog.steam_app DROP COLUMN run;
