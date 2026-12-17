// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using C3Runtime;
using C3World;
using Unity.Entities;

namespace C3Presentation
{
    internal static class C3ClientGameplayDefinitionLookup
    {
        public static bool TryGet(
            C3ClientSession client,
            EntityManager entityManager,
            Entity entity,
            out C3NationUnitId id)
        {
            id = default;
            if (!entityManager.HasComponent<C3NationUnitIndex>(entity) ||
                !C3WorldCatalogAccess.TryGet(entityManager, out C3WorldCatalogs? catalogs))
            {
                return false;
            }

            C3NationUnitIndex index = entityManager.GetComponentData<C3NationUnitIndex>(entity);
            if (!index.IsResolved || index.Value > catalogs.NationUnits.Count) return false;
            id = catalogs.NationUnits.DefinitionAt(index).Id;
            return true;
        }
    }
}
