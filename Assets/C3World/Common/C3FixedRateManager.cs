// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Collections;
using Unity.Core;
using Unity.Entities;
using Unity.Mathematics;

namespace C3World
{
    /// <summary>
    /// The server's fixed tick rate: Unity's FixedRateCatchUpManager, with a
    /// timeline that can start at a continued match's saved time. Unity's
    /// always starts at zero, so a continued server would first catch up the
    /// whole saved match, two ticks a frame, on a clock far behind its own.
    /// </summary>
    public sealed unsafe class C3FixedRateManager : IRateManager
    {
        private double lastUpdateTime;
        private long updateCount;
        private bool didPushTime;
        private double maximumFinalElapsedTime;
        private DoubleRewindableAllocators* oldGroupAllocators;

        public C3FixedRateManager(float timestep)
        {
            Timestep = timestep;
        }

        public float Timestep { get; set; }

        // Null follows the clock. Otherwise the ticks still to play, one a
        // frame whatever the clock says: a match played in steps.
        public long? Owed { get; set; }

        // Before the first update: that update runs at this time.
        public void StartAt(double elapsedTime)
        {
            if (updateCount != 0)
            {
                throw new InvalidOperationException("The fixed rate has already started.");
            }

            lastUpdateTime = elapsedTime;
        }

        public bool ShouldGroupUpdate(ComponentSystemGroup group)
        {
            float maximumDeltaTime = math.max(group.World.MaximumDeltaTime, Timestep);
            if (didPushTime)
            {
                group.World.PopTime();
            }
            else
            {
                maximumFinalElapsedTime = lastUpdateTime + maximumDeltaTime;
            }

            double finalElapsedTime = math.min(maximumFinalElapsedTime, group.World.Time.ElapsedTime);
            // A second ask in one frame comes with the time still pushed.
            if (Owed is { } owed
                    ? owed == 0 || didPushTime
                    : updateCount != 0 && finalElapsedTime - lastUpdateTime < Timestep)
            {
                if (didPushTime)
                {
                    group.World.RestoreGroupAllocator(oldGroupAllocators);
                }

                didPushTime = false;
                return false;
            }

            if (updateCount != 0)
            {
                lastUpdateTime += Timestep;
            }

            if (Owed > 0) Owed--;
            updateCount++;
            group.World.PushTime(new TimeData(lastUpdateTime, Timestep));
            if (!didPushTime)
            {
                didPushTime = true;
                oldGroupAllocators = group.World.CurrentGroupAllocators;
                group.World.SetGroupAllocator(group.RateGroupAllocators);
            }

            return true;
        }
    }
}
