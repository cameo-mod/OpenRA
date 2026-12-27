#region Copyright & License Information
/*
 * Copyright (c) The OpenRA Developers and Contributors
 * This file is part of OpenRA, which is free software. It is made
 * available to you under the terms of the GNU General Public License
 * as published by the Free Software Foundation, either version 3 of
 * the License, or (at your option) any later version. For more
 * information, see COPYING.
 */
#endregion

using System;
using System.IO;
using System.Threading;
using NUnit.Framework;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class StartupRulesTest
	{
		[Test]
		public void SkippingBeforeTheFirstActorDoesNotStartAWorker()
		{
			using var pending = new CancellationTokenSource();
			var started = false;
			Assert.Throws<OperationCanceledException>(() =>
				Ruleset.LoadWithProgress(() => started = true, pending.Cancel, pending.Token));
			Assert.That(started, Is.False);
		}

		[Test]
		public void LateRequestJoinsTheWorkerBeforeRetryingTheScene()
		{
			using var pending = new CancellationTokenSource();
			var updates = 0;
			var finished = false;
			void Load()
			{
				try
				{
					pending.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
					pending.Token.ThrowIfCancellationRequested();
				}
				finally
				{
					finished = true;
				}
			}

			void Update()
			{
				if (++updates == 2)
					pending.Cancel();
			}

			var error = Assert.Throws<OperationCanceledException>(() => Ruleset.LoadWithProgress(Load, Update, pending.Token));
			Assert.That(error.CancellationToken, Is.EqualTo(pending.Token));
			Assert.That(finished, Is.True);

			using var retry = new CancellationTokenSource();
			var loaded = false;
			Ruleset.LoadWithProgress(() => loaded = true, Update, retry.Token);
			Assert.That(loaded, Is.True);
		}

		[Test]
		public void LeavingTheMenuDoesNotMaskMapErrorsOrUnrelatedCancellation()
		{
			using var other = new CancellationTokenSource();
			other.Cancel();
			foreach (var failure in new Exception[] { new InvalidDataException(), new OperationCanceledException(other.Token) })
			{
				using var pending = new CancellationTokenSource();
				void Load()
				{
					pending.Cancel();
					throw failure;
				}

				var error = Assert.Throws<AggregateException>(() => Ruleset.LoadWithProgress(Load, () => { }, pending.Token));
				Assert.That(error.InnerException, Is.SameAs(failure));
			}
		}

		[Test]
		public void FailingProgressStillWaitsForMapWork()
		{
			using var release = new ManualResetEventSlim();
			var finished = false;
			var updates = 0;
			void Update()
			{
				if (++updates == 2)
				{
					release.Set();
					throw new InvalidOperationException();
				}
			}

			Assert.Throws<InvalidOperationException>(() => Ruleset.LoadWithProgress(
				() => finished = release.Wait(TimeSpan.FromSeconds(5)), Update));
			Assert.That(finished, Is.True);
		}
	}
}
