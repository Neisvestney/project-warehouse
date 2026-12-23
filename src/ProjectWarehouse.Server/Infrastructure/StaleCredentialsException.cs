namespace ProjectWarehouse.Server.Infrastructure;

public sealed class StaleCredentialsException()
    : Exception("The verified credentials changed before token issuance."), IExpectedFailure;
