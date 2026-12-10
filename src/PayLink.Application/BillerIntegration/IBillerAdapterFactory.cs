namespace PayLink.Application.BillerIntegration;

public interface IBillerAdapterFactory
{
    bool IsRegistered(string adapter);
    IBillerAdapter Create(string adapter);
}
