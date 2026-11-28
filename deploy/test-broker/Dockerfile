FROM eclipse-mosquitto:2
COPY mosquitto.conf /mosquitto/config/mosquitto.conf
COPY start.sh /usr/local/bin/reeve-mosquitto-start
RUN chmod 0755 /usr/local/bin/reeve-mosquitto-start && chown root:root /usr/local/bin/reeve-mosquitto-start
USER root
CMD ["/usr/local/bin/reeve-mosquitto-start"]
