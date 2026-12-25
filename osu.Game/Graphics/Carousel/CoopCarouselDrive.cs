// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System.Collections.Generic;

namespace osu.Game.Graphics.Carousel
{
    /// <summary>
    /// A host-supplied "drive" for a Peersu! co-op client carousel.
    /// </summary>
    /// <remarks>
    /// When a <see cref="Carousel{T}"/> has an active drive, it stops performing its own
    /// filtering / sorting / grouping and instead displays the <see cref="Items"/> contained
    /// here — each item already positioned at the host's absolute vertical coordinate — and pins
    /// its scroll position to <see cref="ScrollPin"/> so the client mirrors exactly what the host
    /// is seeing. The drive is rebuilt wholesale on every streamed viewport snapshot, so it is
    /// always a consistent slice of the host's carousel (never a stale cumulative list).
    /// </remarks>
    public class CoopCarouselDrive
    {
        /// <summary>
        /// The carousel items to display, each already positioned at the host's absolute
        /// <see cref="CarouselItem.CarouselYPosition"/>.
        /// </summary>
        /// <remarks>
        /// Must be sorted ascending by <see cref="CarouselItem.CarouselYPosition"/> — the carousel
        /// binary-searches this list to compute the on-screen display range.
        /// </remarks>
        public List<CarouselItem> Items { get; } = new List<CarouselItem>();

        /// <summary>
        /// The host's current scroll offset, or <c>null</c> when unknown. The client carousel pins
        /// its scroll to this value every frame.
        /// </summary>
        public double? ScrollPin { get; set; }

        /// <summary>
        /// Whether the client carousel should track the host's scroll (pin to <see cref="ScrollPin"/>
        /// every frame). Re-armed by song select on resume / re-entry, so a mirrored carousel can never
        /// remain stuck in a paused/suppressed scroll state after returning from gameplay.
        /// </summary>
        public bool ScrollTrackingEnabled { get; set; } = true;

        /// <summary>
        /// The total scrollable content height reported by the host, used as the client's scroll
        /// container layout height.
        /// </summary>
        public double ContentHeight { get; set; }

        /// <summary>
        /// The host's currently selected model (matched against <see cref="Items"/>), or
        /// <c>null</c> when the selection is not present in this slice.
        /// </summary>
        public object SelectionModel { get; set; }

        /// <summary>
        /// The total number of filtered results reported by the host, surfaced through the client's
        /// "X matches" status text. Negative when the host did not report one.
        /// </summary>
        public int TotalFilteredCount { get; set; } = -1;
    }
}