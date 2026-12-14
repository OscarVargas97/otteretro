-- #485: un catálogo aceptado antes de saber leer `steam_app` dejó la tabla vacía; se olvida lo aplicado para que «buscar» vuelva a ofrecerlo.
DELETE FROM setting WHERE name = 'catalog.published' AND NOT EXISTS (SELECT 1 FROM catalog.steam_app);
