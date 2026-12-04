using System;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Halibut.Diagnostics;
using Halibut.Transport.Observability;
using Halibut.Transport.Protocol;
using NSubstitute;
using NUnit.Framework;

namespace Halibut.Tests.Transport.Protocol
{
    public class ControlMessageLengthLimitFixture : BaseTest
    {
        const int MaxLength = ControlMessageReader.MaxProtocolLineLength;

        [Test]
        public async Task ReadControlMessageAsync_ShouldReadALineThatIsExactlyTheMaximumLength()
        {
            var line = new string('A', MaxLength);
            using var stream = StreamContaining(line + "\r\n");

            var result = await CreateControlMessageReader().ReadControlMessageAsync(stream, CancellationToken);

            result.Should().Be(line);
        }

        [Test]
        public async Task ReadControlMessageAsync_ShouldThrowAndStopReading_WhenTheLineExceedsTheMaximumLength()
        {
            using var stream = StreamContaining(new string('A', MaxLength * 4) + "\r\n");

            Func<Task> act = async () => await CreateControlMessageReader().ReadControlMessageAsync(stream, CancellationToken);

            await act.Should().ThrowAsync<ProtocolException>().WithMessage($"*maximum length of {MaxLength} bytes*");
            stream.Position.Should().Be(MaxLength + 1, "the reader should stop as soon as the limit is exceeded, rather than buffering the whole line");
        }

        // Each of these reads a line through the MessageExchangeStream, so they check none of them bypass the limit.
        [TestCase("", nameof(MessageExchangeStream.ReadRemoteIdentityAsync), TestName = "{m}_IdentityLine")]
        [TestCase("MX-CLIENT 1.0\r\n", nameof(MessageExchangeStream.ReadRemoteIdentityAsync), TestName = "{m}_LineAfterIdentity")]
        [TestCase("\r\n", nameof(MessageExchangeStream.ExpectNextOrEndAsync), TestName = "{m}_NextOrEndAfterAnEmptyLine")]
        [TestCase("", nameof(MessageExchangeStream.ExpectProceedAsync), TestName = "{m}_Proceed")]
        public async Task MessageExchangeStream_ShouldThrow_WhenALineExceedsTheMaximumLength(string precedingData, string method)
        {
            var sut = CreateMessageExchangeStream(StreamContaining(precedingData + new string('A', MaxLength + 1) + "\r\n"));

            Func<Task> act = method switch
            {
                nameof(MessageExchangeStream.ReadRemoteIdentityAsync) => async () => await sut.ReadRemoteIdentityAsync(CancellationToken),
                nameof(MessageExchangeStream.ExpectNextOrEndAsync) => async () => await sut.ExpectNextOrEndAsync(TimeSpan.FromMinutes(1), CancellationToken),
                nameof(MessageExchangeStream.ExpectProceedAsync) => async () => await sut.ExpectProceedAsync(CancellationToken),
                _ => throw new ArgumentOutOfRangeException(nameof(method), method, null)
            };

            await act.Should().ThrowAsync<ProtocolException>().WithMessage($"*maximum length of {MaxLength} bytes*");
        }

        [Test]
        public async Task ReadRemoteIdentityAsync_ShouldAcceptASubscriberIdentityWithALongSubscriptionUri()
        {
            const string prefix = "MX-SUBSCRIBER 1.0 poll://tentacle/";
            var subscriptionId = new Uri("poll://tentacle/" + new string('a', MaxLength - prefix.Length));
            var identityLine = $"MX-SUBSCRIBER 1.0 {subscriptionId}";
            identityLine.Length.Should().Be(MaxLength);

            var sut = CreateMessageExchangeStream(StreamContaining(identityLine + "\r\n\r\n"));

            var identity = await sut.ReadRemoteIdentityAsync(CancellationToken);

            identity.IdentityType.Should().Be(RemoteIdentityType.Subscriber);
            identity.SubscriptionId.Should().Be(subscriptionId);
        }

        [Test]
        public async Task ReadRemoteIdentityAsync_ShouldOnlyReadABoundedAmountOfData_WhenTheIdentityIsInvalid()
        {
            const string invalidIdentity = "MX-UNKNOWN 1.0\r\n\r\n";
            const int streamReaderBufferSize = 1024; // The StreamReader used for logging may read ahead by up to its buffer size.
            using var stream = StreamContaining(invalidIdentity + new string('A', MaxLength * 4));
            var sut = CreateMessageExchangeStream(stream);

            Func<Task> act = async () => await sut.ReadRemoteIdentityAsync(CancellationToken);

            await act.Should().ThrowAsync<ProtocolException>().WithMessage("*unknown identity type*");
            stream.Position.Should().BeLessThanOrEqualTo(
                invalidIdentity.Length + MessageExchangeStream.MaxRemainingDataToLogAfterInvalidIdentity + streamReaderBufferSize,
                "only a bounded amount of the data following an invalid identity should be read for logging");
        }

        [Test]
        public async Task WebSocketReadTextMessage_ShouldThrow_WhenTheMessageExceedsTheMaximumLength()
        {
            // A message whose frames never complete.
            var webSocket = WebSocketThatReceives(Encoding.UTF8.GetBytes(new string('A', 1000)), endOfMessage: false);

            Func<Task> act = async () => await webSocket.ReadTextMessage(TimeSpan.FromMinutes(1), CancellationToken);

            await act.Should().ThrowAsync<ProtocolException>().WithMessage($"*maximum length of {MaxLength} bytes*");
        }

        static MemoryStream StreamContaining(string data) => new(Encoding.ASCII.GetBytes(data));

        static ControlMessageReader CreateControlMessageReader()
            => new(new NoOpControlMessageObserver(), new HalibutTimeoutsAndLimitsForTestsBuilder().Build());

        MessageExchangeStream CreateMessageExchangeStream(Stream stream)
            => new(stream,
                Substitute.For<IMessageSerializer>(),
                new NoOpControlMessageObserver(),
                new HalibutTimeoutsAndLimitsForTestsBuilder().Build(),
                HalibutLog);

        static WebSocket WebSocketThatReceives(byte[] frame, bool endOfMessage)
        {
            var webSocket = Substitute.For<WebSocket>();
            webSocket.CloseStatus.Returns((WebSocketCloseStatus?)null);
            webSocket.ReceiveAsync(Arg.Any<ArraySegment<byte>>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var segment = callInfo.Arg<ArraySegment<byte>>();
                    Array.Copy(frame, 0, segment.Array!, segment.Offset, frame.Length);
                    return Task.FromResult(new WebSocketReceiveResult(frame.Length, WebSocketMessageType.Text, endOfMessage));
                });
            return webSocket;
        }
    }
}
