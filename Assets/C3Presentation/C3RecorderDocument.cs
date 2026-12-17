// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using System.Linq;
using C3World;
using UnityEngine;

namespace C3Presentation
{
    internal sealed class C3RecorderDocument : IDisposable
    {
        private const double SaveDelay = .25;
        private const double RetryDelay = 1;
        private readonly C3ReplayRecorderPart part;
        private readonly Func<double> clock;
        private double? changedAt;
        private double retryAfter;

        internal C3RecorderDocument(C3ReplayRecorderPart part, bool interfaceShown, Func<double>? clock = null)
        {
            this.part = part;
            this.clock = clock ?? (() => Time.realtimeSinceStartupAsDouble);
            try { (Cameras, Segments) = C3RecorderCodec.Decode(part.Data, interfaceShown); }
            catch (InvalidDataException exception)
            {
                Debug.LogWarning($"C3 cannot read this replay's recorder: {exception.Message}");
                (Cameras, Segments) = C3RecorderCodec.Decode(null, interfaceShown);
            }
            Cameras.Changed += Changed;
            Cameras.Removed += Forget;
            Segments.Changed += Changed;
            part.FlushRequested += Flush;
        }

        internal C3PlacedCameras Cameras { get; }
        internal C3RecordingSegments Segments { get; }

        private void Changed() => changedAt = clock();

        internal byte[]? Capture() => changedAt != null ? C3RecorderCodec.Encode(Cameras, Segments) : part.Data;

        // Authoring kept elsewhere, in place of this one's: the windows
        // showing it keep their lists.
        internal void Restore(byte[] data)
        {
            (C3PlacedCameras cameras, C3RecordingSegments segments) = C3RecorderCodec.Decode(data, Segments.All[0].InterfaceShown);
            Cameras.Restore(cameras.All.ToArray(), cameras.NextNumber);
            Segments.Restore(segments.All.ToArray());
            Flush();
        }

        private void Forget(C3PlacedCamera camera)
        {
            foreach (C3RecordingSegment segment in Segments.All)
            {
                if (segment.StartCamera is C3SegmentCamera.Placed start && start.Camera == camera) segment.StartCamera = new C3SegmentCamera.Live();
                if (segment.EndCamera is C3SegmentCamera.Placed end && end.Camera == camera) segment.EndCamera = new C3SegmentCamera.Live();
            }
        }

        internal void Update()
        {
            double now = clock();
            if (changedAt is { } at && now >= retryAfter && now - at >= SaveDelay) Flush();
        }

        internal void Flush(bool final = false)
        {
            if (changedAt == null) return;
            if (part.Save(C3RecorderCodec.Encode(Cameras, Segments), final))
            {
                changedAt = null;
                retryAfter = 0;
            }
            else retryAfter = clock() + RetryDelay;
        }

        public void Dispose()
        {
            Flush();
            Cameras.Changed -= Changed;
            Cameras.Removed -= Forget;
            Segments.Changed -= Changed;
            part.FlushRequested -= Flush;
        }
    }
}
