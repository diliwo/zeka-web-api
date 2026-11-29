FROM nginx@sha256:a8b39bd9cf0f83869a2162827a0caf6137ddf759d50a171451b335cecc87d236
COPY html/ /usr/share/nginx/html/
COPY my-clients-nginx.conf /etc/nginx/my-clients-nginx.conf
COPY my-clients-upstream.conf /etc/nginx/my-clients-upstream.conf
USER nginx
ENTRYPOINT ["nginx", "-c", "/etc/nginx/my-clients-nginx.conf", "-g", "daemon off;"]
