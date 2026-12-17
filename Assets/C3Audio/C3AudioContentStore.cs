// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using UnityEngine;
using UnityEngine.Networking;

namespace C3Audio
{
    internal sealed class C3AudioClipLease : IDisposable
    {
        private C3AudioContentStore? owner;

        internal C3AudioClipLease(
            C3AudioContentStore sourceOwner,
            string key,
            AudioClip clip)
        {
            owner = sourceOwner;
            Key = key;
            Clip = clip;
        }

        internal string Key { get; }
        public AudioClip Clip { get; }

        public void Dispose()
        {
            C3AudioContentStore? sourceOwner = owner;
            owner = null;
            sourceOwner?.Release(Key);
        }
    }

    internal sealed class C3AudioContentStore : IDisposable
    {
        private readonly Dictionary<string, ClipEntry> clips = new(
            StringComparer.OrdinalIgnoreCase);
        private bool disposed;

        public async Task<C3AudioClipLease> AcquireAsync(
            C3SoundDefinition definition,
            CancellationToken cancellationToken)
        {
            if (disposed)
            {
                throw new ObjectDisposedException(nameof(C3AudioContentStore));
            }

            if (!clips.TryGetValue(definition.FilePath, out ClipEntry entry))
            {
                entry = new ClipEntry(
                    LoadAsync(definition, CancellationToken.None),
                    definition.Stream);
                clips.Add(definition.FilePath, entry);
            }

            entry.LeaseCount++;
            try
            {
                AudioClip clip = await entry.Loading;
                cancellationToken.ThrowIfCancellationRequested();
                return new C3AudioClipLease(this, definition.FilePath, clip);
            }
            catch
            {
                Release(definition.FilePath);
                throw;
            }
        }

        public async Task PreloadAsync(
            C3SoundDefinition definition,
            CancellationToken cancellationToken)
        {
            if (definition.Stream)
            {
                return;
            }

            using C3AudioClipLease lease = await AcquireAsync(
                definition,
                cancellationToken);
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            foreach (ClipEntry entry in clips.Values)
            {
                if (entry.Loading.IsCompletedSuccessfully)
                {
                    C3GeneratedObject.Destroy(entry.Loading.Result);
                }
                else if (!entry.Loading.IsCompleted)
                {
                    _ = DestroyWhenLoadedAsync(entry.Loading);
                }
            }

            clips.Clear();
        }

        internal void Release(string key)
        {
            if (!clips.TryGetValue(key, out ClipEntry entry))
            {
                return;
            }

            entry.LeaseCount = Math.Max(0, entry.LeaseCount - 1);
            if (entry.LeaseCount != 0 || !entry.Loading.IsCompleted)
            {
                return;
            }

            if (!entry.Stream && entry.Loading.IsCompletedSuccessfully)
            {
                return;
            }

            clips.Remove(key);
            if (entry.Loading.IsCompletedSuccessfully)
            {
                C3GeneratedObject.Destroy(entry.Loading.Result);
            }
        }

        private static async Task DestroyWhenLoadedAsync(
            Task<AudioClip> loading)
        {
            try
            {
                C3GeneratedObject.Destroy(await loading);
            }
            catch
            {
                // A failed request has no Unity object to release.
            }
        }

        private static Task<AudioClip> LoadAsync(
            C3SoundDefinition definition,
            CancellationToken cancellationToken)
        {
            UnityWebRequest request = UnityWebRequestMultimedia.GetAudioClip(
                new Uri(definition.FilePath).AbsoluteUri,
                AudioType.OGGVORBIS);
            DownloadHandlerAudioClip handler =
                (DownloadHandlerAudioClip)request.downloadHandler;
            handler.streamAudio = definition.Stream;
            TaskCompletionSource<AudioClip> completion = new(
                TaskCreationOptions.RunContinuationsAsynchronously);
            UnityWebRequestAsyncOperation operation = request.SendWebRequest();
            CancellationTokenRegistration cancellation = cancellationToken.Register(
                request.Abort);
            operation.completed += _ =>
            {
                try
                {
                    if (request.result != UnityWebRequest.Result.Success)
                    {
                        completion.TrySetException(new InvalidOperationException(
                            $"Could not load Cossacks sound '{definition.Name}' " +
                            $"from {definition.FilePath}: {request.error}"));
                        return;
                    }

                    AudioClip clip = DownloadHandlerAudioClip.GetContent(request);
                    clip.name = $"C3 Sound {definition.Name}";
                    C3GeneratedObject.Mark(clip);
                    completion.TrySetResult(clip);
                }
                catch (Exception exception)
                {
                    completion.TrySetException(exception);
                }
                finally
                {
                    cancellation.Dispose();
                    request.Dispose();
                }
            };
            return completion.Task;
        }

        private sealed class ClipEntry
        {
            public ClipEntry(Task<AudioClip> loading, bool stream)
            {
                Loading = loading;
                Stream = stream;
            }

            public Task<AudioClip> Loading { get; }
            public bool Stream { get; }
            public int LeaseCount { get; set; }
        }
    }
}
