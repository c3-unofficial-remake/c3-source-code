// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;

namespace C3World
{
    public sealed class NamedIdCatalog
    {
        private readonly DefinitionKey[] definitions;
        private readonly ContentKey[] content;
        private readonly Dictionary<DefinitionKey, DefinitionId> definitionIds;
        private readonly Dictionary<ContentKey, ContentId> contentIds;

        public NamedIdCatalog(
            IReadOnlyList<DefinitionKey> definitions,
            IReadOnlyList<ContentKey> content)
        {
            this.definitions = CopyValid(
                definitions,
                static key => key.IsValid,
                nameof(definitions));
            this.content = CopyValid(
                content,
                static key => key.IsValid,
                nameof(content));

            definitionIds = BuildIndex(
                this.definitions,
                static index => new DefinitionId((uint)index + 1),
                nameof(definitions));
            contentIds = BuildIndex(
                this.content,
                static index => new ContentId((uint)index + 1),
                nameof(content));
        }

        public int DefinitionCount => definitions.Length;
        public int ContentCount => content.Length;

        public DefinitionId Resolve(DefinitionKey key) => definitionIds[key];
        public ContentId Resolve(ContentKey key) => contentIds[key];

        public bool TryResolve(DefinitionKey key, out DefinitionId id) =>
            definitionIds.TryGetValue(key, out id);

        public bool TryResolve(ContentKey key, out ContentId id) =>
            contentIds.TryGetValue(key, out id);

        public DefinitionKey Definition(DefinitionId id) =>
            definitions[CatalogIndex(id.Value, definitions.Length, nameof(id))];

        public ContentKey Content(ContentId id) =>
            content[CatalogIndex(id.Value, content.Length, nameof(id))];

        private static T[] CopyValid<T>(
            IReadOnlyList<T> source,
            Func<T, bool> isValid,
            string parameterName)
            where T : struct
        {
            T[] copy = new T[source.Count];
            for (int index = 0; index < source.Count; index++)
            {
                if (!isValid(source[index]))
                {
                    throw new ArgumentException(
                        $"The catalog contains an invalid key at index {index}.",
                        parameterName);
                }

                copy[index] = source[index];
            }

            return copy;
        }

        private static Dictionary<TKey, TId> BuildIndex<TKey, TId>(
            IReadOnlyList<TKey> keys,
            Func<int, TId> createId,
            string parameterName)
        {
            Dictionary<TKey, TId> ids = new(keys.Count);
            for (int index = 0; index < keys.Count; index++)
            {
                if (!ids.TryAdd(keys[index], createId(index)))
                {
                    throw new ArgumentException(
                        $"The catalog contains duplicate key '{keys[index]}'.",
                        parameterName);
                }
            }

            return ids;
        }

        private static int CatalogIndex(
            uint id,
            int count,
            string parameterName)
        {
            if (id == 0 || id > count)
            {
                throw new ArgumentOutOfRangeException(parameterName);
            }

            return checked((int)id - 1);
        }
    }
}
