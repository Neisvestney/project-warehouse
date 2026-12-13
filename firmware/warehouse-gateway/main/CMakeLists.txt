idf_component_register(
    SRCS "main.c" "setup.c" "gateway.c" "printer.c"
    PRIV_REQUIRES esp_driver_usb_serial_jtag esp_event esp_netif esp_timer esp-tls esp_wifi
                  http_parser json lwip mbedtls nvs_flash
)
