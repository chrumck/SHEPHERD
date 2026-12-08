namespace IngameScript
{
    public partial class ProductionLedger
    {
        public void AddStock(string key, double amount) => At(key).Stock += amount;
        public void AddCaught(string key, double amount) => At(key).Caught += amount;
        public void AddIncoming(string key, double amount) => At(key).Incoming += amount;
        public void AddOutgoing(string key, double amount) => At(key).Outgoing += amount;
        public void AddProtected(string key, double amount) => At(key).Protected += amount;
        public double Stock(string key) => Of(key).Stock;
        public double Caught(string key) => Of(key).Caught;
        public double Incoming(string key) => Of(key).Incoming;
        public double Outgoing(string key) => Of(key).Outgoing;
    }
}
