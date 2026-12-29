using System;
using System.Threading.Tasks;
using CommonUtilities;
using Xunit;

namespace CommonUtilities.Tests
{
    public class ExceptionHandlingHelperTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void UnobservedTaskException_IsMarkedObservedOnlyWhenAsked(bool setObserved)
        {
            var args = new UnobservedTaskExceptionEventArgs(new AggregateException(new InvalidOperationException("x")));

            ExceptionHandlingHelper.OnUnobservedTaskException(null, args, setObserved);

            Assert.Equal(setObserved, args.Observed);
        }

        [Fact]
        public void AppDomainHandler_AcceptsObjectsThatAreNotExceptions() =>
            ExceptionHandlingHelper.OnAppDomainUnhandledException(this, new UnhandledExceptionEventArgs("not an exception", false));
    }
}
