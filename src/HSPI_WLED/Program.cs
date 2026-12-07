namespace HSPI_WLED
{
    public static class Program
    {
        public static void Main(string[] args)
        {
            var plugin = new HSPI();
            plugin.Connect(args);
        }
    }
}
